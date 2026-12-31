using System.Net;
using System.Text;
using iucs.ace.api.Services;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.application.Dto.WhatsApp;
using iucs.ace.application.Helper;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Integrations;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace iucs.ace.tests
{
    public class WhatsAppCampaignTests : IDisposable
    {
        private sealed class FakeClient : IWhatsAppTemplateClient
        {
            public readonly List<(string To, string Template, IReadOnlyDictionary<string, string> Variables)> Sent = [];
            public Func<string, Exception?> Fail = _ => null;

            public Task<IReadOnlyList<WhatsAppTemplate>> ListTemplatesAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<WhatsAppTemplate>>(
                [
                    new("hello", "en", "UTILITY", "APPROVED", null, "Dear {{1}}, {{2}}", ["1", "2"], [], null),
                    new("photo", "en", "MARKETING", "APPROVED", null, "Hi", [], [], "Templates with a picture are not supported yet."),
                    new("interest", "en", "MARKETING", "APPROVED", null, "Interested, {{1}}?", ["1"], ["Yes", "Not now"], null),
                    new("one_button", "en", "MARKETING", "APPROVED", null, "Interested, {{1}}?", ["1"], ["Yes"], null),
                    new("waiting", "en", "UTILITY", "PENDING", null, "Hi", [], [], null),
                ]);

            public readonly List<WhatsAppNewTemplate> Submitted = [];
            public IReadOnlyList<string> Buttons = [];

            public Task SubmitTemplateAsync(WhatsAppNewTemplate template, CancellationToken cancellationToken = default)
            {
                Submitted.Add(template);
                return Task.CompletedTask;
            }

            public int? PerDay;

            public Task<WhatsAppSendingLimit> GetSendingLimitAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(new WhatsAppSendingLimit(null, PerDay, null));

            public readonly List<string> Deleted = [];

            public Task DeleteTemplateAsync(string name, CancellationToken cancellationToken = default)
            {
                Deleted.Add(name);
                return Task.CompletedTask;
            }

            public Task<string> SendTemplateAsync(string toPhone, string template, string language, IReadOnlyDictionary<string, string> variables, IReadOnlyList<string> buttonIds, CancellationToken cancellationToken = default)
            {
                if (Fail(toPhone) is { } error) throw error;
                Buttons = buttonIds;
                Sent.Add((toPhone, template, variables));
                return Task.FromResult($"wamid.{Sent.Count}");
            }
        }

        private readonly TestDatabase _db = new();
        private readonly FakeClient _client = new();
        private readonly WhatsAppCampaignService _service;

        /// <summary>11:30 in India, inside the hours fee messages are allowed.</summary>
        private static readonly DateTime Daytime = DateTime.UtcNow.Date.AddDays(1).AddHours(6);

        public WhatsAppCampaignTests() => _service = new WhatsAppCampaignService(_db.UnitOfWork, _client,
            new ConfigurationBuilder().AddInMemoryCollection([new("Api:BaseUrl", "https://api.example.test/")]).Build());

        public void Dispose() => _db.Dispose();

        private async Task<User> ParentAsync(string? phone, string first = "Meera")
        {
            var user = await _db.SeedUserAsync($"p-{Guid.NewGuid():N}@test.com", "x");
            user.FirstName = first;
            user.Phone = phone;
            _db.Context.Update(user);
            await _db.Context.SaveChangesAsync();
            return user;
        }

        private static CreateWhatsAppCampaignRequest Request(
            WhatsAppCampaignTrigger trigger = WhatsAppCampaignTrigger.Once, string second = "class news", int offset = 0) => new()
        {
            Name = "Test", Trigger = trigger, TemplateName = "hello", TemplateLanguage = "en", ConsentConfirmed = true, Offset = offset,
            Audience = trigger == WhatsAppCampaignTrigger.Once ? WhatsAppAudience.ActiveParents : null,
            Variables = new() { ["1"] = "{parent_name}", ["2"] = second },
        };

        private async Task<int> RunAsync(DateTime? now = null)
        {
            await _service.QueueDueAsync(now ?? DateTime.UtcNow.AddSeconds(1));
            var sent = await _service.SendQueuedAsync(now ?? DateTime.UtcNow.AddSeconds(1), 50);
            _db.Context.ChangeTracker.Clear();
            return sent;
        }

        private async Task<WhatsAppCampaignDto> CampaignAsync(Guid id) => (await _service.GetOverviewAsync()).Campaigns.Single(c => c.Id == id);

        private static byte[] Receipt(string id, string status) => Encoding.UTF8.GetBytes(
            """{"entry":[{"changes":[{"value":{"statuses":[{"id":"ID","status":"STATUS","errors":[{"title":"Undeliverable"}]}]}}]}]}"""
                .Replace("ID", id).Replace("STATUS", status));

        [Fact]
        public async Task A_campaign_reaches_each_number_once_with_its_own_name_and_then_completes()
        {
            await ParentAsync("098765 43210");
            await ParentAsync("+91 98765 43210", "Same Number");
            await ParentAsync("12345", "Bad Number");
            await ParentAsync(null, "No Number");

            var count = await _service.CountAudienceAsync(new() { Audience = WhatsAppAudience.ActiveParents });
            Assert.Equal((1, 2, 1, 0), (count.WillReceive, count.NoValidPhone, count.SameNumber, count.OptedOut));

            var id = await _service.CreateAsync(Request());
            await RunAsync();
            await RunAsync();

            var sent = Assert.Single(_client.Sent);
            Assert.Equal("919876543210", sent.To);
            Assert.Contains(sent.Variables["1"], new[] { "Meera", "Same Number" });
            Assert.Equal("class news", sent.Variables["2"]);
            var campaign = await CampaignAsync(id);
            Assert.Equal((WhatsAppCampaignStatus.Completed, 1, 2), (campaign.Status, campaign.Sent, campaign.Skipped));
        }

        [Fact]
        public async Task A_scheduled_campaign_waits_and_can_be_cancelled()
        {
            await ParentAsync("9876543210");
            var request = Request();
            request.ScheduledAtUtc = DateTime.UtcNow.AddHours(3);
            var id = await _service.CreateAsync(request);

            Assert.Equal(0, await RunAsync());
            await _service.SetStatusAsync(id, WhatsAppCampaignStatus.Cancelled);
            await RunAsync(DateTime.UtcNow.AddHours(4));

            Assert.Empty(_client.Sent);
            await Assert.ThrowsAsync<ConflictException>(() => _service.SetStatusAsync(id, WhatsAppCampaignStatus.Cancelled));
        }

        [Fact]
        public async Task Bad_requests_are_refused_before_anything_is_queued()
        {
            await ParentAsync("9876543210");
            async Task Refused(Action<CreateWhatsAppCampaignRequest> change)
            {
                var request = Request();
                change(request);
                await Assert.ThrowsAsync<DomainValidationException>(() => _service.CreateAsync(request));
            }

            await Refused(r => r.ConsentConfirmed = false);
            await Refused(r => r.Variables.Remove("2"));
            await Refused(r => r.Variables["2"] = "{amount}");
            await Refused(r => r.TemplateName = "gone");
            await Refused(r => r.TemplateName = "waiting");
            await Refused(r => r.AsksDetails = true);
            await Refused(r => (r.TemplateName, r.AsksDetails) = ("one_button", true));
            await Refused(r => { r.TemplateName = "photo"; r.Variables = []; });
            await Refused(r => r.ScheduledAtUtc = DateTime.UtcNow.AddDays(-1));
            await Refused(r => r.Audience = WhatsAppAudience.Batch);
            await Refused(r => { r.Trigger = WhatsAppCampaignTrigger.ClassReminder; r.Offset = 0; });
            Assert.Empty(await _db.Context.WhatsAppCampaigns.ToListAsync());
        }

        [Fact]
        public async Task An_account_problem_keeps_everyone_waiting_and_a_bad_number_fails_alone()
        {
            await ParentAsync("9876543210", "One");
            await ParentAsync("9876543211", "Two");
            var id = await _service.CreateAsync(Request());

            _client.Fail = _ => new WhatsAppSendException("Token expired", accountWide: true);
            Assert.Equal(1, await RunAsync());
            var waiting = await CampaignAsync(id);
            Assert.Equal((WhatsAppCampaignStatus.Sending, 2, "Token expired"), (waiting.Status, waiting.Waiting, waiting.LastError));
            Assert.Equal(0, await RunAsync());

            _client.Fail = to => to.EndsWith('1') ? new WhatsAppSendException("Not on WhatsApp", accountWide: false) : null;
            await RunAsync(DateTime.UtcNow.AddMinutes(6));
            var done = await CampaignAsync(id);
            Assert.Equal((WhatsAppCampaignStatus.Completed, 1, 1, null), (done.Status, done.Sent, done.Failed, done.LastError));
        }

        [Fact]
        public async Task No_answer_is_never_retried()
        {
            await ParentAsync("9876543210");
            var id = await _service.CreateAsync(Request());
            _client.Fail = _ => new TaskCanceledException();
            await RunAsync();
            _client.Fail = _ => null;
            await RunAsync(DateTime.UtcNow.AddHours(1));

            Assert.Empty(_client.Sent);
            Assert.Equal(1, (await CampaignAsync(id)).Failed);
        }

        [Fact]
        public async Task Stop_ends_messages_and_start_brings_them_back()
        {
            await ParentAsync("9876543210");
            Assert.NotNull(await _service.HandleOptOutAsync(new("w1", "919876543210", null, " Stop. ", null)));
            Assert.NotNull(await _service.HandleOptOutAsync(new("w2", "919876543210", null, "STOP", null)));
            Assert.Null(await _service.HandleOptOutAsync(new("w3", "919876543210", null, "Please stop calling at night", null)));

            Assert.Equal(1, (await _service.CountAudienceAsync(new() { Audience = WhatsAppAudience.ActiveParents })).OptedOut);
            await Assert.ThrowsAsync<DomainValidationException>(() => _service.CreateAsync(Request()));

            Assert.NotNull(await _service.HandleOptOutAsync(new("w4", "919876543210", null, "START", null)));
            Assert.Null(await _service.HandleOptOutAsync(new("w5", "919876543210", null, "START", null)));
            await _service.CreateAsync(Request());
            await RunAsync();
            Assert.Single(_client.Sent);
        }

        [Fact]
        public async Task Someone_who_stops_while_queued_gets_nothing()
        {
            await ParentAsync("9876543210");
            var id = await _service.CreateAsync(Request());
            await _service.QueueDueAsync(DateTime.UtcNow.AddSeconds(1));
            await _service.HandleOptOutAsync(new("w1", "919876543210", null, "STOP", null));
            await _service.SendQueuedAsync(DateTime.UtcNow, 50);

            Assert.Empty(_client.Sent);
            Assert.Equal(1, (await CampaignAsync(id)).Skipped);
        }

        [Fact]
        public async Task Receipts_only_move_a_message_forward()
        {
            await ParentAsync("9876543210");
            var id = await _service.CreateAsync(Request());
            await RunAsync();

            await _service.ApplyReceiptsAsync(Receipt("wamid.1", "read"));
            await _service.ApplyReceiptsAsync(Receipt("wamid.1", "delivered"));
            await _service.ApplyReceiptsAsync(Receipt("wamid.1", "failed"));
            await _service.ApplyReceiptsAsync(Receipt("wamid.other", "read"));

            var message = Assert.Single(await _service.GetMessagesAsync(id));
            Assert.Equal((WhatsAppMessageStatus.Read, null), (message.Status, message.Error));
        }

        [Fact]
        public async Task A_new_enquiry_is_messaged_once_and_older_ones_are_left_alone()
        {
            _db.Context.Add(new Lead { Name = "Old", Phone = "9876500000" });
            await _db.Context.SaveChangesAsync();
            await Task.Delay(20);
            await _service.CreateAsync(Request(WhatsAppCampaignTrigger.NewLead, offset: 2));
            await Task.Delay(20);
            _db.Context.Add(new Lead { Name = "+91 98765 11111", Phone = "9876511111" });
            _db.Context.Add(new Lead { Name = "Joined", Phone = "9876522222", Status = LeadStatus.Enrolled });
            await _db.Context.SaveChangesAsync();

            Assert.Equal(0, await RunAsync());
            await RunAsync(DateTime.UtcNow.AddHours(3));
            await RunAsync(DateTime.UtcNow.AddHours(4));

            var sent = Assert.Single(_client.Sent);
            Assert.Equal(("919876511111", "Parent"), (sent.To, sent.Variables["1"]));
        }

        private async Task<(User Parent, Child Child, Batch Batch)> FamilyAsync()
        {
            var parent = await ParentAsync("9876543210");
            var teacher = await _db.SeedUserAsync($"t-{Guid.NewGuid():N}@test.com", "x", UserRole.Teacher);
            var child = new Child { StudentProfile = new StudentProfile { UserId = parent.Id }, FirstName = "Kabir", LastName = "Shah" };
            var course = new Course
            {
                CourseCategory = new CourseCategory { Name = "Phonics", DepartmentId = WellKnownDepartments.Phonics },
                Name = "Phonics 1", DepartmentId = WellKnownDepartments.Phonics, TotalSessions = 24, DurationMinutes = 30,
            };
            var batch = new Batch { Course = course, TeacherProfile = new TeacherProfile { UserId = teacher.Id }, Name = "Morning", Capacity = 5 };
            _db.Context.AddRange(child, batch, new BatchEnrollment { Batch = batch, Child = child });
            await _db.Context.SaveChangesAsync();
            return (parent, child, batch);
        }

        [Fact]
        public async Task A_fee_reminder_names_the_next_instalment_and_goes_once_in_the_daytime()
        {
            var (_, child, _) = await FamilyAsync();
            var due = IstTime.DateOf(Daytime).AddDays(2);
            var invoice = new Invoice
            {
                InvoiceNumber = "INV-9", StudentProfileId = child.StudentProfileId, ChildId = child.Id, DepartmentId = WellKnownDepartments.Phonics,
                PaymentAccount = new PaymentAccount { Name = "A", DepartmentId = WellKnownDepartments.Phonics, GatewayProvider = "test", GatewayAccountRef = "r" },
                Amount = 12000, AmountPaid = 5000, Status = InvoiceStatus.PartiallyPaid, DueDate = due, IssuedAtUtc = DateTime.UtcNow,
                Installments = [new() { Sequence = 1, Amount = 4000, DueDate = due.AddDays(-30) }, new() { Sequence = 2, Amount = 8000, DueDate = due }],
            };
            _db.Context.Add(invoice);
            await _db.Context.SaveChangesAsync();
            await _service.CreateAsync(Request(WhatsAppCampaignTrigger.FeeDue, "{child_name}: {amount} by {due_date}", 3));

            Assert.Equal(0, await RunAsync(Daytime.AddHours(12)));
            await RunAsync(Daytime);
            await RunAsync(Daytime.AddHours(1));

            var text = Assert.Single(_client.Sent).Variables["2"];
            Assert.Equal($"Kabir: ₹7,000 by {due.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture)}", text);
        }

        [Fact]
        public async Task A_fee_paid_while_the_message_waits_is_not_asked_for()
        {
            var (_, child, _) = await FamilyAsync();
            var invoice = new Invoice
            {
                InvoiceNumber = "INV-8", StudentProfileId = child.StudentProfileId, DepartmentId = WellKnownDepartments.Phonics,
                PaymentAccount = new PaymentAccount { Name = "A", DepartmentId = WellKnownDepartments.Phonics, GatewayProvider = "test", GatewayAccountRef = "r" },
                Amount = 100, DueDate = IstTime.DateOf(Daytime), IssuedAtUtc = DateTime.UtcNow,
            };
            _db.Context.Add(invoice);
            await _db.Context.SaveChangesAsync();
            var id = await _service.CreateAsync(Request(WhatsAppCampaignTrigger.FeeDue));
            Assert.Equal(1, await _service.QueueDueAsync(Daytime));
            await _db.UnitOfWork.Repository<Invoice>().ExecuteUpdateAsync(i => i.Id == invoice.Id, s => s.SetProperty(i => i.Status, InvoiceStatus.Paid));

            await _service.SendQueuedAsync(Daytime, 50);
            Assert.Empty(_client.Sent);
            Assert.Equal(1, (await CampaignAsync(id)).Skipped);
        }

        [Fact]
        public async Task A_class_reminder_uses_the_parents_clock_follows_a_moved_class_and_skips_leave_and_absence()
        {
            var (parent, child, batch) = await FamilyAsync();
            var start = Daytime.AddHours(2);
            ClassSession At(DateTime at) => new() { BatchId = batch.Id, TeacherProfileId = batch.TeacherProfileId, ScheduledStartAtUtc = at, ScheduledEndAtUtc = at.AddMinutes(30) };
            var session = At(start);
            var onLeave = At(start.AddHours(2));
            var absent = At(start.AddHours(1));
            _db.Context.AddRange(session, onLeave, absent, At(start.AddHours(48)));
            _db.Context.Add(new LeaveRequest { TeacherProfileId = batch.TeacherProfileId, StartAtUtc = onLeave.ScheduledStartAtUtc, EndAtUtc = onLeave.ScheduledEndAtUtc, Reason = "x" });
            _db.Context.Add(new SessionAttendance { ClassSession = absent, ChildId = child.Id, ParticipantType = ParticipantType.Student, Status = AttendanceStatus.Absent });
            await _db.Context.SaveChangesAsync();
            await _service.CreateAsync(Request(WhatsAppCampaignTrigger.ClassReminder, "{child_name} at {class_time}", 24));

            await RunAsync(Daytime);
            await RunAsync(Daytime.AddMinutes(10));
            Assert.Equal("Kabir at 1:30 PM", Assert.Single(_client.Sent).Variables["2"]);

            await _db.UnitOfWork.Repository<ClassSession>().ExecuteUpdateAsync(
                s => s.Id == session.Id, s => s.SetProperty(x => x.ScheduledStartAtUtc, start.AddMinutes(30)));
            await _db.UnitOfWork.Repository<User>().ExecuteUpdateAsync(u => u.Id == parent.Id, s => s.SetProperty(u => u.TimeZoneId, "Asia/Dubai"));
            await RunAsync(Daytime.AddMinutes(20));
            Assert.Equal("Kabir at 12:30 PM", _client.Sent[^1].Variables["2"]);
            Assert.Equal(2, _client.Sent.Count);
        }

        [Fact]
        public async Task A_paused_automation_sends_nothing_until_it_is_switched_on()
        {
            var id = await _service.CreateAsync(Request(WhatsAppCampaignTrigger.NewLead));
            await _service.SetStatusAsync(id, WhatsAppCampaignStatus.Paused);
            _db.Context.Add(new Lead { Name = "While paused", Phone = "9876533333" });
            await _db.Context.SaveChangesAsync();
            await RunAsync();
            await Task.Delay(20);
            await _service.SetStatusAsync(id, WhatsAppCampaignStatus.Active);
            await RunAsync();
            Assert.Empty(_client.Sent);

            _db.Context.Add(new Lead { Name = "Asha", Phone = "9876544444" });
            await _db.Context.SaveChangesAsync();
            await RunAsync();
            Assert.Equal("Asha", Assert.Single(_client.Sent).Variables["1"]);
        }

        [Theory]
        [InlineData("9876543210", "919876543210")]
        [InlineData("09876543210", "919876543210")]
        [InlineData("919876543210", "919876543210")]
        [InlineData("+971 50 123 4567", "971501234567")]
        [InlineData("00971501234567", "971501234567")]
        [InlineData("+65 9123 4567", "6591234567")]
        [InlineData("1234567890", null)]
        [InlineData("98765", null)]
        [InlineData("+91 98765", null)]
        [InlineData("", null)]
        public void Numbers_get_a_country_code_or_are_refused(string raw, string? expected) =>
            Assert.Equal(expected, WhatsAppCampaignService.NormalisePhone(raw));

        [Fact]
        public async Task Tapping_Yes_collects_the_details_on_one_lead_even_with_the_menu_bot_off()
        {
            await ParentAsync("9876543210");
            _db.Context.Add(new WhatsAppBotSettings { AppSecretProtected = "x" });
            _db.Context.Add(new CourseCategory { Name = "Phonics", DepartmentId = WellKnownDepartments.Phonics });
            await _db.Context.SaveChangesAsync();
            var request = Request();
            (request.Name, request.TemplateName, request.AsksDetails) = ("New Year offer", "interest", true);
            var id = await _service.CreateAsync(request);
            await RunAsync();
            Assert.Equal(new[] { "interest:yes", "interest:no" }, _client.Buttons);

            var bot = WhatsAppBotTests.NewBot(_db, _db.UnitOfWork);
            var n = 0;
            async Task<WhatsAppOutcome> Say(string? text, string? choice = null, string? context = null)
            {
                var message = new WhatsAppInbound($"in.{++n}", "919876543210", "🌸", text, choice, context);
                Assert.True(await bot.IsInterestReplyAsync(message));
                await _service.NoteInterestAsync(message);
                return (await bot.HandleAsync(message))!;
            }

            Assert.False(await bot.IsInterestReplyAsync(new("in.0", "919876543210", null, "Hello", null)));
            var tap = Assert.Single(WhatsAppBotService.Parse(Encoding.UTF8.GetBytes(
                """{"entry":[{"changes":[{"value":{"messages":[{"id":"in.1","from":"919876543210","type":"button","context":{"id":"wamid.1"},"button":{"text":"Yes","payload":"interest:yes"}}]}}]}]}""")));
            Assert.Contains("your name", (await Say(tap.Text, tap.ChoiceId, tap.ContextId)).Reply.Body);
            Assert.Contains("type your name", (await Say("👍")).Reply.Body);
            Assert.Equal("Thank you, Asha Rao! What is your child's name?", (await Say(" Asha   Rao ")).Reply.Body);
            Assert.Equal("How old is Kabir?", (await Say("Kabir")).Reply.Body);
            var courses = (await Say("6 years")).Reply;
            Assert.Equal(
                new[] { "Junior Readers", "Phonics", "Grammar Level 1", "Grammar Level 2", "Public Speaking", "Creative Writing", "Maths" },
                courses.Options.Select(o => o.Title).ToArray());
            // No teacher, so no free demo time: the form asks for a call time instead.
            Assert.Contains("counsellor to call you", (await Say(null, "course:Phonics")).Reply.Body);
            Assert.True((await Say(null, "call:evening")).Alert);
            Assert.False(await bot.IsInterestReplyAsync(new("in.9", "919876543210", null, "Thanks", null)));

            var lead = Assert.Single(await _db.Context.Leads.AsNoTracking().ToListAsync());
            Assert.Equal(("Asha Rao", "Kabir", "6 years", "Phonics", "New Year offer", true),
                (lead.Name, lead.ChildName, lead.ChildAge, lead.Interest, lead.Campaign, lead.WantsCall));
            Assert.NotNull(lead.FollowUpOn);
            Assert.Contains("CALLBACK REQUESTED: Evening", lead.Notes);
            Assert.Equal(1, (await CampaignAsync(id)).Interested);
        }

        [Fact]
        public async Task The_details_form_ends_on_No_on_menu_and_after_a_day()
        {
            var bot = WhatsAppBotTests.NewBot(_db, _db.UnitOfWork);
            var n = 0;
            WhatsAppInbound From(string? text, string? choice = null) => new($"x.{++n}", "919876543210", null, text, choice);

            await bot.HandleAsync(From(null, "interest:yes"));
            await bot.HandleAsync(From(null, "interest:no"));
            Assert.False(await bot.IsInterestReplyAsync(From("Asha")));

            await bot.HandleAsync(From(null, "interest:yes"));
            Assert.Equal("Menu", (await bot.HandleAsync(From("Menu")))!.Reply.ListButton);
            Assert.False(await bot.IsInterestReplyAsync(From("Asha")));

            await bot.HandleAsync(From(null, "interest:yes"));
            await _db.UnitOfWork.Repository<WhatsAppInterestForm>().ExecuteUpdateAsync(f => true, s => s.SetProperty(f => f.LastReplyAtUtc, DateTime.UtcNow.AddHours(-25)));
            Assert.False(await bot.IsInterestReplyAsync(From("Asha")));
        }

        [Fact]
        public async Task A_campaign_can_go_to_one_lead_group()
        {
            var leads = new LeadService(_db.UnitOfWork);
            async Task<Guid> Add(string phone, params string[] groups) =>
                (await leads.AddManualAsync(new ManualLeadRequest { Name = "P" + phone[^1], Phone = phone, Groups = [.. groups] })).Id;
            await Add("9800000001", "Grammar", " grammar ", "Public speaking");
            await Add("9800000002", "Grammar Level 1");
            var third = await Add("9800000003");

            Assert.Equal(new[] { ("Grammar", 1), ("Grammar Level 1", 1), ("Public speaking", 1) },
                (await _service.GetLeadGroupsAsync()).Select(g => (g.Name, g.Leads)).ToArray());
            var request = Request();
            (request.Audience, request.LeadGroup) = (WhatsAppAudience.Leads, "Grammar");
            var id = await _service.CreateAsync(request);
            await RunAsync();
            Assert.Equal("919800000001", Assert.Single(_client.Sent).To);
            Assert.Equal("Grammar", (await CampaignAsync(id)).LeadGroup);

            // Moving a lead into a group; a save without groups leaves them alone.
            await leads.UpdateAsync(third, new UpdateLeadRequest { Groups = ["Grammar"] });
            await leads.UpdateAsync(third, new UpdateLeadRequest { Notes = "x" });
            Assert.Equal(2, (await _service.CountAudienceAsync(new() { Audience = WhatsAppAudience.Leads, LeadGroup = "Grammar" })).WillReceive);
            await Assert.ThrowsAsync<DomainValidationException>(() => leads.UpdateAsync(third, new UpdateLeadRequest { Groups = ["a;b"] }));

            // Several groups at once reach the union of leads (OR, not AND).
            Assert.Equal(3, (await _service.CountAudienceAsync(
                new() { Audience = WhatsAppAudience.Leads, LeadGroup = "Grammar; Grammar Level 1" })).WillReceive);
        }

        [Fact]
        public async Task A_send_over_the_limit_is_split_and_reaches_every_number_once()
        {
            _db.Context.Add(new Integration
            {
                Key = "whatsapp", Name = "WhatsApp", Category = IntegrationCategory.Messaging, IsEnabled = true,
                ConfigJson = """{"maxBatchRecipients":"25"}""",
            });
            for (var i = 0; i < 60; i++) _db.Context.Add(new Lead { Name = "P" + i, Phone = $"+9198000000{i:00}" });
            // The same people again: two leads can share one number.
            for (var i = 0; i < 20; i++) _db.Context.Add(new Lead { Name = "Again" + i, Phone = $"+9198000000{i:00}" });
            await _db.Context.SaveChangesAsync();
            var request = Request();
            request.Audience = WhatsAppAudience.Leads;
            var start = DateTime.UtcNow;

            await _service.CreateAsync(request);

            var campaigns = (await _service.GetOverviewAsync()).Campaigns.OrderBy(c => c.ScheduledAtUtc).ToList();
            Assert.Equal(new[] { "Test (batch 1 of 3)", "Test (batch 2 of 3)", "Test (batch 3 of 3)" }, campaigns.Select(c => c.Name).ToArray());
            Assert.Equal(new[] { 30d, 60d }, campaigns.Skip(1).Select(c => (c.ScheduledAtUtc - campaigns[0].ScheduledAtUtc)!.Value.TotalMinutes).ToArray());

            await RunAsync(start.AddMinutes(1));
            Assert.InRange(_client.Sent.Count, 1, 59);
            await RunAsync(start.AddMinutes(31));
            await RunAsync(start.AddMinutes(61));
            await RunAsync(start.AddMinutes(91));
            Assert.Equal(60, _client.Sent.Count);
            Assert.Equal(60, _client.Sent.Select(m => m.To).Distinct().Count());
        }

        [Fact]
        public async Task Answers_show_only_for_people_who_tapped_Yes_and_come_from_the_lead_they_updated()
        {
            var old = new Lead { Name = "Yes", Phone = "+919800000001", ChildAge = "4" };
            _db.Context.AddRange(old, new Lead { Name = "Asha", Phone = "+919800000002", ChildAge = "7" });
            await _db.Context.SaveChangesAsync();
            var request = Request();
            (request.Audience, request.TemplateName, request.Variables) = (WhatsAppAudience.Leads, "interest", new() { ["1"] = "x" });
            var id = await _service.CreateAsync(request);
            await RunAsync();
            _db.Context.Add(new Lead
            {
                Name = "Deepan", Phone = "+91 98000-00001", ChildAge = "8", WantsCall = true,
                Notes = "[31 Dec 09:02] WhatsApp: CALLBACK REQUESTED: Morning\n[31 Dec 09:05] WhatsApp: CALLBACK REQUESTED: Afternoon\nSpoke to them",
            });
            await _db.Context.SaveChangesAsync();
            Assert.All(await _service.GetMessagesAsync(id), m => Assert.Null(m.ResponseAnswers));

            var tapped = await _db.Context.WhatsAppCampaignMessages.AsNoTracking().SingleAsync(m => m.Phone == "919800000001");
            await _service.NoteInterestAsync(new WhatsAppInbound("in.1", "919800000001", null, "Yes", "interest:yes", tapped.ProviderMessageId));

            var messages = await _service.GetMessagesAsync(id);
            Assert.Equal(("Deepan", "8"), (messages.Single(m => m.Phone == "919800000001").ResponseAnswers!["Parent"], messages.Single(m => m.Phone == "919800000001").ResponseAnswers!["Age"]));
            Assert.Equal("Afternoon", messages.Single(m => m.Phone == "919800000001").ResponseAnswers!["Callback"]);
            Assert.Null(messages.Single(m => m.Phone == "919800000002").ResponseAnswers);
        }

        [Fact]
        public async Task Only_a_template_that_follows_Metas_rules_is_submitted()
        {
            CreateWhatsAppTemplateRequest Good() => new()
            {
                Name = "are_you_interested", Language = "en", Category = "MARKETING", Body = "Hello {{1}}, are you interested?",
                Examples = ["Meera"], Footer = "Reply STOP to stop", QuickReplies = ["Yes", "Not now"],
            };
            async Task Refused(Action<CreateWhatsAppTemplateRequest> change)
            {
                var request = Good();
                change(request);
                await Assert.ThrowsAsync<DomainValidationException>(() => _service.SubmitTemplateAsync(request));
            }

            await Refused(r => r.Name = "Are You");
            await Refused(r => r.Body = "{{1}}, are you interested?");
            await Refused(r => r.Body = "Hello {{1}}");
            await Refused(r => r.Body = "Hello {{2}}, hi");
            await Refused(r => r.Examples = []);
            await Refused(r => r.QuickReplies = ["Yes", "yes"]);
            await Refused(r => r.Category = "AUTHENTICATION");
            Assert.Empty(_client.Submitted);

            await _service.SubmitTemplateAsync(Good());
            Assert.Equal("are_you_interested", Assert.Single(_client.Submitted).Name);
        }

        [Fact]
        public async Task A_new_template_is_submitted_in_the_shape_Meta_expects()
        {
            var http = new FakeHttp(HttpStatusCode.OK, """{"id":"1","status":"PENDING"}""");
            await (await SenderAsync(http)).SubmitTemplateAsync(new("ask", "en", "MARKETING", "Hi {{1}}, ok?", ["Meera"], "ACE", ["Yes"]));

            Assert.Equal("https://graph.facebook.com/v27.0/222/message_templates", http.Url);
            Assert.Equal(
                """{"name":"ask","language":"en","category":"MARKETING","components":[{"type":"BODY","text":"Hi {{1}}, ok?","example":{"body_text":[["Meera"]]}},{"type":"FOOTER","text":"ACE"},{"type":"BUTTONS","buttons":[{"type":"QUICK_REPLY","text":"Yes"}]}]}""",
                http.Body);
        }

        // ------------------------------------------------ the real Meta client, over a fake connection

        private sealed class FakeHttp(HttpStatusCode status, string answer) : HttpMessageHandler, IHttpClientFactory
        {
            public string? Url;
            public string? Body;

            public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Url = request.RequestUri!.ToString();
                Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(status) { Content = new StringContent(answer) };
            }
        }

        private async Task<WhatsAppSender> SenderAsync(FakeHttp http)
        {
            _db.Context.Add(new Integration
            {
                Key = "whatsapp", Name = "WhatsApp", Category = IntegrationCategory.Messaging, IsEnabled = true,
                ConfigJson = """{"phoneNumberId":"111","accessToken":"secret","businessAccountId":"222"}""",
            });
            await _db.Context.SaveChangesAsync();
            return new WhatsAppSender(_db.UnitOfWork, http, new ConfigurationBuilder().Build(), NullLogger<WhatsAppSender>.Instance);
        }

        [Fact]
        public async Task A_template_is_sent_in_the_shape_Meta_expects()
        {
            var http = new FakeHttp(HttpStatusCode.OK, """{"messages":[{"id":"wamid.X"}]}""");
            var id = await (await SenderAsync(http)).SendTemplateAsync("919876543210", "fee", "en", new Dictionary<string, string> { ["2"] = "b", ["1"] = "a" }, ["interest:yes"]);

            Assert.Equal("wamid.X", id);
            Assert.Equal("https://graph.facebook.com/v27.0/111/messages", http.Url);
            Assert.Equal(
                """{"messaging_product":"whatsapp","to":"919876543210","type":"template","template":{"name":"fee","language":{"code":"en"},"components":[{"type":"body","parameters":[{"type":"text","text":"a"},{"type":"text","text":"b"}]},{"type":"button","sub_type":"quick_reply","index":"0","parameters":[{"type":"payload","payload":"interest:yes"}]}]}}""",
                http.Body);
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest, 131026, false)]
        [InlineData(HttpStatusCode.BadRequest, 131042, true)]
        [InlineData(HttpStatusCode.Unauthorized, 190, true)]
        [InlineData(HttpStatusCode.InternalServerError, 0, true)]
        public async Task Metas_errors_are_told_apart(HttpStatusCode status, int code, bool accountWide)
        {
            var sender = await SenderAsync(new FakeHttp(status, $$$"""{"error":{"message":"Reason","code":{{{code}}}}}"""));
            var error = await Assert.ThrowsAsync<WhatsAppSendException>(() => sender.SendTemplateAsync("919876543210", "fee", "en", new Dictionary<string, string>(), []));
            Assert.Equal(("Reason", accountWide), (error.Message, error.AccountWide));
        }

        [Theory]
        [InlineData("TIER_250", 250)]
        [InlineData("TIER_2K", 2000)]
        [InlineData("TIER_100K", 100000)]
        [InlineData("TIER_UNLIMITED", null)]
        public async Task Metas_daily_limit_is_read(string tier, int? perDay)
        {
            var http = new FakeHttp(HttpStatusCode.OK, $$"""{"whatsapp_business_manager_messaging_limit":"{{tier}}","quality_rating":"GREEN","id":"111"}""");
            Assert.Equal(new WhatsAppSendingLimit(tier, perDay, "GREEN"), await (await SenderAsync(http)).GetSendingLimitAsync());
            Assert.Equal("https://graph.facebook.com/v27.0/111?fields=whatsapp_business_manager_messaging_limit,quality_rating", http.Url);
        }

        [Fact]
        public async Task An_unreadable_daily_limit_is_unknown_rather_than_an_error()
        {
            var sender = await SenderAsync(new FakeHttp(HttpStatusCode.BadRequest, """{"error":{"message":"No","code":100}}"""));
            Assert.Null((await sender.GetSendingLimitAsync()).PerDay);
        }

        private async Task ParentsAsync(int count)
        {
            for (var i = 0; i < count; i++) await ParentAsync($"98765{i:00000}");
        }

        [Fact]
        public async Task Sending_stops_at_the_daily_limit_and_carries_on_the_next_day()
        {
            await ParentsAsync(5);
            _client.PerDay = 3;
            var id = await _service.CreateAsync(Request());

            await RunAsync();
            await RunAsync();
            Assert.Equal(3, _client.Sent.Count);
            var waiting = await CampaignAsync(id);
            Assert.Equal(WhatsAppCampaignStatus.Sending, waiting.Status);
            Assert.Contains("daily limit of 3", waiting.LastError);
            Assert.Equal(3, (await _service.GetLimitAsync()).UsedLast24Hours);

            await RunAsync(DateTime.UtcNow.AddHours(25));
            await RunAsync(DateTime.UtcNow.AddHours(25));
            Assert.Equal(5, _client.Sent.Select(s => s.To).Distinct().Count());
            Assert.Equal(WhatsAppCampaignStatus.Completed, (await CampaignAsync(id)).Status);
        }

        [Fact]
        public async Task A_template_that_mostly_fails_is_held_and_tried_again_after_an_hour()
        {
            await ParentsAsync(60);
            var attempts = 0;
            _client.Fail = _ => ++attempts % 2 == 0 ? new WhatsAppSendException("Payment issue.", false) : null;
            var id = await _service.CreateAsync(Request());
            await _service.QueueDueAsync(DateTime.UtcNow.AddSeconds(1));

            // Asked for 500, but the first go is a small test.
            await _service.SendQueuedAsync(DateTime.UtcNow.AddSeconds(1), 500);
            Assert.Equal(50, attempts);
            await _service.SendQueuedAsync(DateTime.UtcNow.AddSeconds(2), 500);
            Assert.Equal(50, attempts);
            _db.Context.ChangeTracker.Clear();
            var held = await CampaignAsync(id);
            Assert.StartsWith("On hold: 25 of the last 50 messages failed. Most common reason: Payment issue.", held.LastError);

            _client.Fail = _ => null;
            await _service.SendQueuedAsync(DateTime.UtcNow.AddMinutes(62), 500);
            _db.Context.ChangeTracker.Clear();
            Assert.Equal(35, _client.Sent.Count);
            Assert.Equal(WhatsAppCampaignStatus.Completed, (await CampaignAsync(id)).Status);
        }

        [Fact]
        public async Task Try_again_now_sends_one_small_group_from_a_held_campaign()
        {
            await ParentsAsync(120);
            _client.Fail = _ => new WhatsAppSendException("Payment issue.", false);
            var id = await _service.CreateAsync(Request());
            await _service.QueueDueAsync(DateTime.UtcNow.AddSeconds(1));
            await _service.SendQueuedAsync(DateTime.UtcNow.AddSeconds(1), 500);
            await _service.SendQueuedAsync(DateTime.UtcNow.AddSeconds(2), 500);
            _client.Fail = _ => null;
            await _service.SendQueuedAsync(DateTime.UtcNow.AddSeconds(3), 500);
            Assert.Empty(_client.Sent);

            await _service.SetStatusAsync(id, WhatsAppCampaignStatus.Sending);
            _db.Context.ChangeTracker.Clear();
            await _service.SendQueuedAsync(DateTime.UtcNow.AddSeconds(4), 500);
            Assert.Equal(50, _client.Sent.Count);
            await Assert.ThrowsAsync<ConflictException>(() => _service.SetStatusAsync(id, WhatsAppCampaignStatus.Sending));
        }

        [Theory]
        [InlineData("This message was not delivered to maintain healthy ecosystem engagement.")]
        [InlineData("User's number is part of an experiment")]
        public async Task People_Meta_leaves_out_do_not_hold_the_campaign(string reason)
        {
            await ParentsAsync(120);
            var attempts = 0;
            _client.Fail = _ => ++attempts % 2 == 0 ? new WhatsAppSendException(reason, false) : null;
            var id = await _service.CreateAsync(Request());
            await _service.QueueDueAsync(DateTime.UtcNow.AddSeconds(1));
            for (var i = 1; i <= 4; i++) await _service.SendQueuedAsync(DateTime.UtcNow.AddSeconds(i), 50);
            _db.Context.ChangeTracker.Clear();
            Assert.Equal((120, WhatsAppCampaignStatus.Completed), (attempts, (await CampaignAsync(id)).Status));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task People_over_Metas_personal_limit_get_one_more_try_after_a_day(bool autoRetry)
        {
            await ParentsAsync(2);
            var request = Request();
            var id = await _service.CreateAsync(request);
            await RunAsync();
            var blocked = (await _db.Context.WhatsAppCampaignMessages.AsNoTracking().FirstAsync()).ProviderMessageId!;
            byte[] Blocked(string wamid) => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Receipt(wamid, "failed"))
                .Replace("Undeliverable", "This message was not delivered to maintain healthy ecosystem engagement."));
            await _service.ApplyReceiptsAsync(Blocked(blocked));
            var offered = await CampaignAsync(id);
            Assert.Equal((1, false), (offered.Retryable, offered.AutoRetry));
            Assert.InRange(offered.RetryFromUtc!.Value, DateTime.UtcNow.AddHours(23.9), DateTime.UtcNow.AddHours(24));
            await _service.SetAutoRetryAsync(id, true);
            await _service.SetAutoRetryAsync(id, autoRetry);

            await RunAsync(DateTime.UtcNow.AddHours(23));
            Assert.Equal(2, _client.Sent.Count);
            Assert.Equal(WhatsAppCampaignStatus.Completed, (await CampaignAsync(id)).Status);

            await RunAsync(DateTime.UtcNow.AddHours(24.1));
            Assert.Equal(autoRetry ? 3 : 2, _client.Sent.Count);
            Assert.Equal(WhatsAppCampaignStatus.Completed, (await CampaignAsync(id)).Status);
            if (!autoRetry) return;

            // Only once, even when Meta blocks it again.
            await _service.ApplyReceiptsAsync(Blocked("wamid.3"));
            var after = await CampaignAsync(id);
            Assert.Equal((1, 0), (after.Failed, after.Retryable));
            await RunAsync(DateTime.UtcNow.AddHours(50));
            Assert.Equal(3, _client.Sent.Count);
        }

        [Fact]
        public async Task Templates_are_read_and_unsupported_ones_are_explained()
        {
            var http = new FakeHttp(HttpStatusCode.OK, """
                {"data":[
                  {"name":"b_fee","language":"en","category":"UTILITY","status":"REJECTED","rejected_reason":"INVALID_FORMAT","components":[{"type":"BODY","text":"Hi {{1}}, pay {{2}}. Thanks {{1}}"},{"type":"FOOTER","text":"ACE"},{"type":"BUTTONS","buttons":[{"type":"QUICK_REPLY","text":"Yes"}]}]},
                  {"name":"a_photo","language":"en","category":"MARKETING","components":[{"type":"HEADER","format":"IMAGE"},{"type":"BODY","text":"Hi"}]}]}
                """);
            var templates = await (await SenderAsync(http)).ListTemplatesAsync();

            Assert.StartsWith("https://graph.facebook.com/v27.0/222/message_templates?limit=200", http.Url);
            Assert.NotNull(templates[0].Problem);
            Assert.Null(templates[1].Problem);
            Assert.Equal(new[] { "1", "2" }, templates[1].Variables);
            Assert.Equal(("REJECTED", "INVALID_FORMAT", "Yes"), (templates[1].Status, templates[1].RejectedReason, templates[1].QuickReplies.Single()));
        }

        // ------------------------------------------------ demo reminders

        private async Task<DemoBooking> DemoAsync(DateTime start, string? phone = "9876543210", ConversionStatus stage = ConversionStatus.DemoScheduled)
        {
            var teacher = await _db.SeedUserAsync($"t-{Guid.NewGuid():N}@test.com", "x", UserRole.Teacher);
            var booking = new DemoBooking
            {
                ParentName = "Meera Shah", ParentEmail = "m@test.com", ParentPhone = phone, ChildName = "Kabir", ConversionStatus = stage,
                ClassSession = new ClassSession
                {
                    Type = SessionType.Demo, TeacherProfile = new TeacherProfile { UserId = teacher.Id },
                    ScheduledStartAtUtc = start, ScheduledEndAtUtc = start.AddMinutes(30),
                },
            };
            _db.Context.Add(booking);
            await _db.Context.SaveChangesAsync();
            _db.Context.ChangeTracker.Clear();
            return booking;
        }

        private Task MoveAsync(DemoBooking booking, DateTime start) => _db.UnitOfWork.Repository<ClassSession>().ExecuteUpdateAsync(
            s => s.Id == booking.ClassSessionId, s => s.SetProperty(x => x.ScheduledStartAtUtc, start));

        [Fact]
        public async Task A_demo_reminder_goes_once_per_start_time_with_the_join_link()
        {
            var start = Daytime.AddHours(5);
            var demo = await DemoAsync(start);
            await DemoAsync(start, "9876500001", ConversionStatus.NotInterested);
            await DemoAsync(start.AddHours(40), "9876500002");
            await DemoAsync(start, null);
            var onLeave = await DemoAsync(start, "9876500003");
            _db.Context.Add(new LeaveRequest
            {
                TeacherProfileId = onLeave.ClassSession!.TeacherProfileId, StartAtUtc = start.AddHours(-1), EndAtUtc = start.AddHours(1), Reason = "x",
            });
            await _db.Context.SaveChangesAsync();
            var id = await _service.CreateAsync(Request(WhatsAppCampaignTrigger.DemoReminder, "{child_name} {demo_date} {demo_time} {demo_link}", 6));
            await _service.CreateAsync(Request(WhatsAppCampaignTrigger.ClassReminder, offset: 24));

            await RunAsync(start.AddHours(-7));
            Assert.Empty(_client.Sent);
            await RunAsync(Daytime);
            await RunAsync(Daytime.AddMinutes(10));
            var sent = Assert.Single(_client.Sent);
            var day = start.ToString("ddd, d MMM", System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(("919876543210", "Meera Shah", $"Kabir {day} 4:30 PM https://api.example.test/api/demo-bookings/{demo.Id}/join"),
                (sent.To, sent.Variables["1"], sent.Variables["2"]));
            Assert.Equal(1, (await CampaignAsync(id)).Skipped);

            await MoveAsync(demo, start.AddMinutes(30));
            await RunAsync(Daytime.AddMinutes(20));
            Assert.Equal(2, _client.Sent.Count);
            Assert.Contains("5:00 PM", _client.Sent[^1].Variables["2"]);
        }

        [Fact]
        public async Task A_queued_demo_reminder_is_left_out_when_the_demo_moves_or_is_cancelled_or_they_stop()
        {
            var start = Daytime.AddHours(1);
            var moved = await DemoAsync(start, "9876500001");
            var cancelled = await DemoAsync(start, "9876500002");
            var lost = await DemoAsync(start, "9876500003");
            await DemoAsync(start, "9876500004");
            await DemoAsync(start, "9876500005");
            var id = await _service.CreateAsync(Request(WhatsAppCampaignTrigger.DemoReminder, offset: 2));
            Assert.Equal(5, await _service.QueueDueAsync(Daytime));

            await MoveAsync(moved, start.AddDays(2));
            await _db.UnitOfWork.Repository<ClassSession>().ExecuteUpdateAsync(
                s => s.Id == cancelled.ClassSessionId, s => s.SetProperty(x => x.Status, SessionStatus.Cancelled));
            await _db.UnitOfWork.Repository<DemoBooking>().ExecuteUpdateAsync(
                b => b.Id == lost.Id, s => s.SetProperty(x => x.ConversionStatus, ConversionStatus.NotInterested));
            await _service.HandleOptOutAsync(new("w1", "919876500004", null, "STOP", null));
            await _service.SendQueuedAsync(Daytime, 50);

            Assert.Equal("919876500005", Assert.Single(_client.Sent).To);
            Assert.Equal(4, (await CampaignAsync(id)).Skipped);
        }

        [Fact]
        public async Task A_demo_reminder_waits_an_hour_after_the_booking()
        {
            async Task Book(string phone, DateTime bookedAt, DateTime start)
            {
                var demo = await DemoAsync(start, phone);
                await _db.UnitOfWork.Repository<ClassSession>().ExecuteUpdateAsync(
                    s => s.Id == demo.ClassSessionId, s => s.SetProperty(x => x.CreatedAtUtc, bookedAt));
            }
            await Book("9876500001", Daytime, Daytime.AddHours(3));
            await Book("9876500002", Daytime, Daytime.AddMinutes(50));
            await Book("9876500003", Daytime.AddDays(-2), Daytime.AddHours(3));
            await _service.CreateAsync(Request(WhatsAppCampaignTrigger.DemoReminder, offset: 24));

            await RunAsync(Daytime.AddMinutes(1));
            await RunAsync(Daytime.AddMinutes(59));
            Assert.Equal("919876500003", Assert.Single(_client.Sent).To);

            await RunAsync(Daytime.AddMinutes(61));
            await RunAsync(Daytime.AddMinutes(70));
            Assert.Equal(new[] { "919876500003", "919876500001" }, _client.Sent.Select(s => s.To).ToArray());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(49)]
        public async Task A_demo_reminder_needs_1_to_48_hours(int hours) =>
            await Assert.ThrowsAsync<DomainValidationException>(() => _service.CreateAsync(Request(WhatsAppCampaignTrigger.DemoReminder, offset: hours)));
    }
}
