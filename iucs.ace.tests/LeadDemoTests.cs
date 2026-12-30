using iucs.ace.api.Controllers;
using iucs.ace.application;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Admission;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.application.Dto.Sessions;
using iucs.ace.application.Helper;
using iucs.ace.application.Services;
using iucs.ace.domain.Common;
using iucs.ace.domain.Data;
using iucs.ace.domain.Data.Interceptors;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace iucs.ace.tests
{
    public class LeadDemoTests : IDisposable
    {
        private const string Phone = "+91 98765 43210";

        /// <summary>Stands in for a database that refuses the enquiry but accepted the booking.</summary>
        private sealed class RefuseLeads : SaveChangesInterceptor
        {
            public bool On;

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
                On && eventData.Context!.ChangeTracker.Entries<Lead>().Any(e => e.State == EntityState.Added
                    || e.Properties.Any(p => p.Metadata.Name != nameof(Lead.UpdatedAtUtc) && !Equals(p.CurrentValue, p.OriginalValue)))
                    ? throw new InvalidOperationException("Simulated failure.")
                    : base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        /// <summary>Counts the queries that read enquiries.</summary>
        private sealed class CountQueries : DbCommandInterceptor
        {
            public int Count;
            public bool LoseNextLeadRead;

            private sealed class SerializationFailure : System.Data.Common.DbException
            {
                public override string SqlState => "40001";
            }

            public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
                System.Data.Common.DbCommand command, CommandEventData eventData,
                InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
            {
                Count++;
                if (LoseNextLeadRead && command.CommandText.Contains("FROM \"lead", StringComparison.Ordinal))
                {
                    LoseNextLeadRead = false;
                    throw new SerializationFailure();
                }
                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

        private sealed class Mailbox : application.Common.Interfaces.IEmailSender
        {
            public readonly List<(string To, string Subject)> Sent = [];
            public bool Fail;

            public Task SendAsync(string toEmail, string subject, string body, CancellationToken cancellationToken = default)
            {
                if (Fail) throw new InvalidOperationException("Simulated SMTP failure.");
                Sent.Add((toEmail, subject));
                return Task.CompletedTask;
            }
        }

        private readonly TestDatabase _db = new();
        private readonly RefuseLeads _refuse = new();
        private readonly CountQueries _queries = new();
        private readonly AceDbContext _context;
        private readonly UnitOfWork _uow;
        private readonly AuditLogService _audit;
        private readonly NotificationService _notifications;
        private readonly SessionService _sessions;
        private readonly UserService _users;
        private readonly DemoBookingService _demos;
        private readonly Mailbox _email = new();
        private readonly LeadService _leads;
        private Guid _teacherId;

        /// <summary>The context as the API builds it: the audit interceptor first, then the enquiry one.</summary>
        public LeadDemoTests()
        {
            _context = new AceDbContext(new DbContextOptionsBuilder<AceDbContext>()
                .UseSqlite((SqliteConnection)_db.Context.Database.GetDbConnection())
                .AddInterceptors(new AuditableEntityInterceptor(_db.CurrentUser),
                    new LeadStageInterceptor(NullLogger<LeadStageInterceptor>.Instance), _refuse, _queries)
                .Options);
            _uow = new UnitOfWork(_context);
            _audit = new AuditLogService(_uow, _db.CurrentUser);
            var email = _email;
            var templates = new EmailTemplateService(_uow, _audit, new MemoryCache(new MemoryCacheOptions()));
            var configuration = new ConfigurationBuilder().Build();
            _notifications = new NotificationService(_uow, email, templates, NullLogger<NotificationService>.Instance);
            _sessions = new SessionService(_uow, _audit, new PayoutService(_uow, _audit, _notifications, configuration), _notifications,
                _db.CurrentUser, new FakeJitsiTokenService(), new ClassSessionEventLogService(_uow), new FakeTokenService(), new ClassroomPresenceTracker());
            _users = new UserService(_uow, new BcryptPasswordHasher(), _notifications, templates, _audit, email, new FakeWhatsAppSender(),
                new FakeSmsSender(), new FakeBulkFileReader(), new AesGcmPinVault(Options.Create(new PinVaultOptions { Key = new string('k', 40) })),
                NullLogger<UserService>.Instance);
            _demos = new DemoBookingService(_uow, _audit, email, templates, new FakeCrmNotifier(), new FakeJitsiTokenService(),
                _notifications, _users, _sessions, configuration, NullLogger<DemoBookingService>.Instance, _db.CurrentUser);
            _leads = new LeadService(_uow, _demos);
        }

        public void Dispose()
        {
            _context.Dispose();
            _db.Dispose();
        }

        /// <summary>An hour of the day <paramref name="days"/> from now that is the same date in UTC and India.</summary>
        private static DateTime At(int days, int hour = 6) => DateTime.UtcNow.Date.AddDays(days).AddHours(hour);

        private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));

        private async Task<Guid> TeacherAsync()
        {
            if (_teacherId != default) return _teacherId;
            var user = await _db.SeedUserAsync("teacher@test.com", "x", UserRole.Teacher);
            var teacher = new TeacherProfile { UserId = user.Id };
            _db.Context.Add(teacher);
            await _db.Context.SaveChangesAsync();
            return _teacherId = teacher.Id;
        }

        private async Task<DemoBookingDto> BookAsync(string child = "Asha", int hour = 6, string phone = "098765-43210", int days = 3) =>
            await _demos.CreateAsync(new CreateDemoBookingRequest
            {
                ParentName = "Ravi Iyer", ParentPhone = phone, ChildName = child, ChildAge = 7, TeacherProfileId = await TeacherAsync(),
                ScheduledStartAtUtc = At(days, hour), ScheduledEndAtUtc = At(days, hour).AddMinutes(30),
            });

        private Task<LeadDto> EnquiryAsync(string? child = null) =>
            _leads.AddManualAsync(new ManualLeadRequest { Name = "Ravi", Phone = Phone, ChildName = child });

        private async Task<LeadDto> OnlyLeadAsync() => Assert.Single(await _leads.ListAsync());

        private async Task<LeadDto> LeadOfAsync(Guid bookingId) => (await _leads.ListAsync()).Single(l => l.DemoBookingId == bookingId);

        private Task SetAsync(Guid bookingId, ConversionStatus status) =>
            _demos.UpdateConversionStatusAsync(bookingId, new UpdateConversionStatusRequest { ConversionStatus = status });

        private static BookLeadDemoRequest Demo(string child = "Asha", int hour = 6) =>
            new() { ChildName = child, ChildAge = 7, StartAtUtc = At(3, hour) };

        // 1. Every booking has its enquiry

        [Fact]
        public async Task A_booking_joins_the_enquiry_with_the_same_number()
        {
            var enquiry = await EnquiryAsync();

            var booking = await BookAsync();

            var lead = await OnlyLeadAsync();
            Assert.Equal(enquiry.Id, lead.Id);
            Assert.Equal((LeadStatus.DemoBooked, booking.Id, "Asha", "7"), (lead.Status, lead.DemoBookingId!.Value, lead.ChildName, lead.ChildAge));
            Assert.Equal(DateOnly.FromDateTime(At(3)), lead.FollowUpOn);
            Assert.Equal((At(3), ConversionStatus.DemoScheduled), (lead.DemoAtUtc!.Value, lead.DemoStage!.Value));
            Assert.Equal(("Ravi", "whatsapp"), (lead.Name, lead.Source));
        }

        [Fact]
        public async Task The_same_ten_digits_in_another_country_are_another_parent()
        {
            var indian = await _leads.AddManualAsync(new ManualLeadRequest { Name = "Ravi", Phone = "+91 92555 50134" });

            var american = await BookAsync("Asha", 6, "+1 925 555 0134");
            Assert.NotEqual(indian.Id, (await LeadOfAsync(american.Id)).Id);
            Assert.Null((await _leads.ListAsync()).Single(l => l.Id == indian.Id).DemoBookingId);

            var local = await BookAsync("Dev", 8, "09255550134"); // no country code means India
            Assert.Equal(indian.Id, (await LeadOfAsync(local.Id)).Id);
        }

        [Theory]
        [InlineData(true, "staff")]
        [InlineData(false, "whatsapp")]
        public async Task A_booking_with_no_enquiry_adds_one(bool signedIn, string source)
        {
            _db.CurrentUser.UserId = signedIn ? Guid.NewGuid() : null;

            var booking = await BookAsync();

            var lead = await OnlyLeadAsync();
            Assert.Equal((source, booking.Id, "Ravi Iyer", LeadStatus.DemoBooked), (lead.Source, lead.DemoBookingId!.Value, lead.Name, lead.Status));
            Assert.Null(lead.Email); // the internal login key of a parent without an email is not an address
        }

        [Fact]
        public async Task A_website_booking_adds_a_direct_enquiry()
        {
            await TeacherAsync();
            await new StoreService(_uow, _audit, _demos).BookDemoAsync(new CreateStoreDemoBookingRequest
            {
                ParentName = "Ravi", ParentEmail = "ravi@test.com", ParentPhone = Phone, ChildName = "Asha", PreferredStartAtUtc = At(3),
            });

            var lead = await OnlyLeadAsync();
            Assert.Equal(("direct", "ravi@test.com", LeadStatus.DemoBooked), (lead.Source, lead.Email, lead.Status));
        }

        [Fact]
        public async Task A_direct_admission_joins_the_enquiry_without_a_demo()
        {
            await EnquiryAsync();

            var booking = await _demos.CreateDirectAdmissionLeadAsync(new CreateDirectAdmissionLeadRequest
            {
                ParentName = "Ravi", ParentPhone = Phone, ChildName = "Asha",
            });

            var lead = await OnlyLeadAsync();
            Assert.Equal((booking.Id, LeadStatus.Contacted, Today), (lead.DemoBookingId!.Value, lead.Status, lead.FollowUpOn!.Value));
            Assert.Null(lead.DemoAtUtc);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_failed_link_leaves_the_booking_and_the_next_save_alone(bool known)
        {
            if (known) await EnquiryAsync();
            _refuse.On = true;

            var booking = await BookAsync();
            await _uow.SaveChangesAsync();
            _refuse.On = false;
            await _uow.SaveChangesAsync();

            Assert.True(await _db.Context.DemoBookings.AnyAsync(b => b.Id == booking.Id));
            var leads = await _leads.ListAsync();
            Assert.Equal(known ? 1 : 0, leads.Count);
            Assert.All(leads, l => Assert.Null(l.DemoBookingId));
        }

        [Fact]
        public async Task The_api_context_carries_the_interceptor()
        {
            var services = new ServiceCollection().AddLogging();
            services.AddDbContext<AceDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddApplication();
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();

            var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<AceDbContext>>();
            Assert.Contains(options.FindExtension<CoreOptionsExtension>()!.Interceptors!, i => i is LeadStageInterceptor);
        }

        // 2. The stage follows the booking

        [Fact]
        public async Task The_stage_follows_the_booking()
        {
            var booking = await BookAsync();

            await SetAsync(booking.Id, ConversionStatus.NotInterested); // also cancels the class
            var lost = await OnlyLeadAsync();
            Assert.Equal((LeadStatus.Lost, null), (lost.Status, lost.FollowUpOn));

            await SetAsync(booking.Id, ConversionStatus.FollowUpInProgress);
            Assert.Equal(LeadStatus.DemoBooked, (await OnlyLeadAsync()).Status);

            await SetAsync(booking.Id, ConversionStatus.Enrolled);
            var enrolled = await OnlyLeadAsync();
            Assert.Equal((LeadStatus.Enrolled, null, ConversionStatus.Enrolled), (enrolled.Status, enrolled.FollowUpOn, enrolled.DemoStage));
        }

        [Fact]
        public async Task A_cancelled_class_needs_a_follow_up_today_and_a_new_time_moves_it()
        {
            var booking = await BookAsync();

            var moved = await _demos.RescheduleAsync(booking.Id, new RescheduleSessionRequest
            {
                ScheduledStartAtUtc = At(5), ScheduledEndAtUtc = At(5).AddMinutes(30),
            });
            var lead = await OnlyLeadAsync();
            Assert.Equal((LeadStatus.DemoBooked, DateOnly.FromDateTime(At(5)), At(5)), (lead.Status, lead.FollowUpOn!.Value, lead.DemoAtUtc!.Value));

            await _sessions.CancelAsync(moved.ClassSessionId!.Value, new CancelSessionRequest { Reason = "Teacher ill" });
            lead = await OnlyLeadAsync();
            Assert.Equal((LeadStatus.Contacted, Today), (lead.Status, lead.FollowUpOn!.Value));
            Assert.Null(lead.DemoAtUtc);
            Assert.Null(lead.DemoStage);
        }

        [Fact]
        public async Task A_second_child_gets_their_own_enquiry()
        {
            await EnquiryAsync();
            var first = await BookAsync("Asha", 6);
            var second = await BookAsync("Dev", 8);

            await SetAsync(first.Id, ConversionStatus.Enrolled);
            await SetAsync(second.Id, ConversionStatus.NotInterested);

            Assert.Equal(("Asha", LeadStatus.Enrolled), ((await LeadOfAsync(first.Id)).ChildName, (await LeadOfAsync(first.Id)).Status));
            Assert.Equal(("Dev", LeadStatus.Lost), ((await LeadOfAsync(second.Id)).ChildName, (await LeadOfAsync(second.Id)).Status));
        }

        [Fact]
        public async Task An_enrolled_family_is_not_moved_back_by_another_booking_for_the_same_child()
        {
            var old = await BookAsync("Asha", 6);
            var latest = await BookAsync("Asha Iyer", 8);
            Assert.Equal(latest.Id, (await OnlyLeadAsync()).DemoBookingId);

            await SetAsync(old.Id, ConversionStatus.Enrolled); // enrolled through the earlier booking
            Assert.Equal((LeadStatus.Enrolled, old.Id), ((await OnlyLeadAsync()).Status, (await OnlyLeadAsync()).DemoBookingId!.Value));

            await SetAsync(latest.Id, ConversionStatus.NotInterested);
            Assert.Equal(LeadStatus.Enrolled, (await OnlyLeadAsync()).Status);

            var again = await BookAsync("Asha", 10);
            Assert.Equal(LeadStatus.Enrolled, (await OnlyLeadAsync()).Status);
            await SetAsync(again.Id, ConversionStatus.NotInterested);
            Assert.Equal(LeadStatus.Enrolled, (await OnlyLeadAsync()).Status);
        }

        [Fact]
        public async Task A_stage_set_by_staff_stays_until_the_booking_changes_stage()
        {
            var booking = await BookAsync();
            var lead = await OnlyLeadAsync();

            await _leads.UpdateAsync(lead.Id, new UpdateLeadRequest { Status = LeadStatus.Lost });
            await SetAsync(booking.Id, ConversionStatus.DemoCompleted);
            Assert.Equal(LeadStatus.Lost, (await OnlyLeadAsync()).Status);

            await _leads.UpdateAsync(lead.Id, new UpdateLeadRequest { Status = LeadStatus.Enrolled });
            await SetAsync(booking.Id, ConversionStatus.NotInterested);
            Assert.Equal(LeadStatus.Enrolled, (await OnlyLeadAsync()).Status);
        }

        [Fact]
        public async Task A_booking_from_before_the_link_still_enrols_its_enquiry()
        {
            var old = new DemoBooking { ParentName = "Ravi", ParentEmail = "ravi@test.com", ParentPhone = Phone, ChildName = "Asha" };
            _context.Add(old);
            await _uow.SaveChangesAsync();
            await EnquiryAsync();

            old.ConversionStatus = ConversionStatus.Enrolled;
            await _uow.SaveChangesAsync();

            var lead = await OnlyLeadAsync();
            Assert.Equal((LeadStatus.Enrolled, old.Id), (lead.Status, lead.DemoBookingId!.Value));
        }

        [Fact]
        public async Task A_manual_admission_is_enrolled_only_once_the_fee_is_in()
        {
            var course = new Course
            {
                CourseCategory = new CourseCategory { Name = "Reading", DepartmentId = WellKnownDepartments.Phonics },
                Name = "Super Reader", DepartmentId = WellKnownDepartments.Phonics, Price = 9500, IsActive = true,
            };
            _db.Context.AddRange(course, new PaymentAccount
            {
                Name = "Phonics", DepartmentId = WellKnownDepartments.Phonics, GatewayProvider = "simulated", GatewayAccountRef = "ph",
            });
            await _db.Context.SaveChangesAsync();
            var booking = await BookAsync();
            var billing = new BillingService(_uow, _audit, new FakePaymentGateway(), _notifications, _db.CurrentUser, new FakeBulkFileReader(), new FakeInvoicePdfGenerator());
            var batches = new BatchService(_uow, _audit, _notifications);
            var admission = new ManualAdmissionService(_uow, _demos, _users,
                new EnrollmentService(_uow, _audit, billing, batches, new FakeBulkFileReader()), billing, batches, _audit,
                new ConfigurationBuilder().Build(), NullLogger<ManualAdmissionService>.Instance);

            var admitted = await admission.AdmitAsync(booking.Id, new ManualAdmissionRequest
            {
                ParentName = "Ravi", ParentPhone = "9876543210", ChildFirstName = "Asha", ChildDateOfBirth = new DateOnly(2018, 1, 1), CourseId = course.Id,
            });
            Assert.Equal((LeadStatus.DemoBooked, ConversionStatus.PaymentPending), ((await OnlyLeadAsync()).Status, (await OnlyLeadAsync()).DemoStage!.Value));

            await billing.RecordPaymentAsync(admitted.InvoiceId!.Value, new application.Dto.Billing.RecordPaymentRequest { Amount = 9500 });
            Assert.Equal(LeadStatus.Enrolled, (await OnlyLeadAsync()).Status);
        }

        // Free times, leave and holidays

        private Task<DemoBookingDto> MoveAsync(Guid bookingId, int hour, int days = 3) =>
            _demos.RescheduleAsync(bookingId, new RescheduleSessionRequest
            {
                ScheduledStartAtUtc = At(days, hour), ScheduledEndAtUtc = At(days, hour).AddMinutes(30),
            });

        private async Task<List<DateTime>> FreeAsync() =>
            (await new StoreService(_uow, _audit, _demos).ListAvailableDemoSlotsAsync(DateOnly.FromDateTime(At(3)), null)).Select(s => s.StartAtUtc).ToList();

        private async Task LeaveAsync(int fromHour, int toHour, LeaveStatus status = LeaveStatus.Approved, params Guid[] classes)
        {
            _db.Context.Add(new LeaveRequest
            {
                TeacherProfileId = await TeacherAsync(), StartAtUtc = At(3, fromHour), EndAtUtc = At(3, toHour), Reason = "Family", Status = status,
                IsClassWise = classes.Length > 0, Sessions = classes.Select(c => new LeaveRequestSession { ClassSessionId = c }).ToList(),
            });
            await _db.Context.SaveChangesAsync();
        }

        [Fact]
        public async Task A_teacher_on_leave_is_not_offered_booked_or_moved_to()
        {
            await LeaveAsync(6, 8);
            var booking = await BookAsync("Asha", 9);

            var free = await FreeAsync();
            Assert.DoesNotContain(At(3, 6), free);
            Assert.DoesNotContain(At(3, 7), free);
            Assert.Contains(At(3, 8), free);

            var picked = await Assert.ThrowsAsync<DomainValidationException>(() => BookAsync("Dev", 7));
            Assert.Contains("approved leave", picked.Message);
            var auto = await Assert.ThrowsAsync<DomainValidationException>(() => _demos.CreateAsync(new CreateDemoBookingRequest
            {
                ParentName = "Ravi", ParentPhone = Phone, ChildName = "Dev",
                ScheduledStartAtUtc = At(3, 7), ScheduledEndAtUtc = At(3, 7).AddMinutes(30),
            }));
            Assert.Contains("No teacher is available", auto.Message);
            await Assert.ThrowsAsync<DomainValidationException>(() => MoveAsync(booking.Id, 7));
        }

        [Fact]
        public async Task Only_approved_leave_counts()
        {
            await LeaveAsync(6, 8, LeaveStatus.Pending);

            Assert.Contains(At(3, 6), await FreeAsync());
            await BookAsync("Asha", 6);
        }

        [Fact]
        public async Task A_class_wise_leave_blocks_its_classes_but_not_the_time_between()
        {
            var first = await BookAsync("Asha", 5);
            var last = await BookAsync("Dev", 9);
            await _sessions.CancelAsync(first.ClassSessionId!.Value, new CancelSessionRequest { Reason = "Leave" });
            await _sessions.CancelAsync(last.ClassSessionId!.Value, new CancelSessionRequest { Reason = "Leave" });
            await LeaveAsync(5, 10, LeaveStatus.Approved, first.ClassSessionId.Value, last.ClassSessionId.Value);

            var free = await FreeAsync();
            Assert.DoesNotContain(At(3, 5), free);
            Assert.DoesNotContain(At(3, 9), free);
            Assert.Contains(At(3, 7), free);
            await Assert.ThrowsAsync<DomainValidationException>(() => BookAsync("Mia", 9));
            await BookAsync("Mia", 7);
        }

        [Fact]
        public async Task No_time_is_offered_on_a_holiday_as_none_can_be_moved_there()
        {
            var booking = await BookAsync("Asha", 6, days: 4);
            Assert.NotEmpty(await FreeAsync());
            _db.Context.Add(new Holiday { Name = "Pongal", Date = DateOnly.FromDateTime(At(3)) });
            await _db.Context.SaveChangesAsync();

            Assert.Empty(await FreeAsync());
            await Assert.ThrowsAsync<DomainValidationException>(() => MoveAsync(booking.Id, 6));
        }

        /// <summary>One connection runs one command at a time, so only the outcome after the first move is shown here.</summary>
        [Fact]
        public async Task Two_demos_cannot_be_moved_to_the_same_teacher_and_time()
        {
            var first = await BookAsync("Asha", 6);
            var second = await BookAsync("Dev", 8);

            await MoveAsync(first.Id, 10);
            await Assert.ThrowsAsync<DomainValidationException>(() => MoveAsync(second.Id, 10));

            Assert.Equal(At(3, 8), (await _demos.GetAsync(second.Id)).ScheduledStartAtUtc);
            Assert.Equal(At(3, 8), (await LeadOfAsync(second.Id)).DemoAtUtc);
        }

        [Fact]
        public async Task A_move_the_database_aborts_is_retried_whole_and_mailed_once()
        {
            var booking = await BookAsync();
            _email.Sent.Clear();
            _queries.LoseNextLeadRead = true;

            await MoveAsync(booking.Id, 10);

            Assert.False(_queries.LoseNextLeadRead);
            Assert.Equal(2, await _db.Context.ClassSessions.CountAsync()); // the old time and one new one
            Assert.Equal(At(3, 10), (await OnlyLeadAsync()).DemoAtUtc);
            Assert.Single(_email.Sent, m => m.To == "teacher@test.com");
        }

        [Fact]
        public async Task Notes_cut_to_length_lose_the_broken_first_line_with_the_bot_lines()
        {
            _context.Add(new Lead
            {
                Name = "Ravi", Phone = Phone, Notes = ("me: Asha\nStaff note\n[29 Dec 18:00] WhatsApp: " + new string('x', Lead.NotesMaxLength))[..Lead.NotesMaxLength],
            });
            await _uow.SaveChangesAsync();

            await DeleteFamilyAsync();

            Assert.Equal("Staff note", (await OnlyLeadAsync()).Notes);
        }

        // Edits from a screen that is out of date

        [Fact]
        public async Task An_edit_is_refused_once_the_lead_changed_elsewhere()
        {
            var seen = await EnquiryAsync();
            Assert.Equal(seen.CreatedAtUtc, seen.UpdatedAtUtc);
            UpdateLeadRequest Edit(DateTime? at) => new() { Status = LeadStatus.Contacted, Notes = "Called", UpdatedAtUtc = at };

            await Task.Delay(20);
            var booking = await BookAsync(); // linking counts as a change
            var error = await Assert.ThrowsAsync<ConflictException>(() => _leads.UpdateAsync(seen.Id, Edit(seen.UpdatedAtUtc)));
            Assert.StartsWith("This enquiry changed while you had it open.", error.Message);
            var linked = await OnlyLeadAsync();
            Assert.Equal((LeadStatus.DemoBooked, null), (linked.Status, linked.Notes));

            await Task.Delay(20);
            await _sessions.CancelAsync(booking.ClassSessionId!.Value, new CancelSessionRequest { Reason = "Parent cancelled" }); // so does the booking
            await Assert.ThrowsAsync<ConflictException>(() => _leads.UpdateAsync(seen.Id, Edit(linked.UpdatedAtUtc)));

            var latest = await OnlyLeadAsync();
            await Task.Delay(20);
            // Half a microsecond is what PostgreSQL drops, not a change.
            var saved = await _leads.UpdateAsync(seen.Id, Edit(latest.UpdatedAtUtc.AddTicks(5)));
            Assert.Equal("Called", saved.Notes);
            Assert.True(saved.UpdatedAtUtc > latest.UpdatedAtUtc);
            await _leads.UpdateAsync(seen.Id, Edit(null));
        }

        // The teacher who loses a demo hears of it

        private const string Unassigned = "You've been unassigned from a demo class";

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 0)] // staff see to it themselves, as before
        public async Task A_demo_cancelled_without_staff_is_told_to_its_teacher(bool signedIn, int mails)
        {
            var booking = await BookAsync();
            _db.CurrentUser.UserId = signedIn ? Guid.NewGuid() : null;

            await _sessions.CancelAsync(booking.ClassSessionId!.Value, new CancelSessionRequest { Reason = "Parent cancelled on WhatsApp" });

            Assert.Equal(mails, _email.Sent.Count(m => m.To == "teacher@test.com" && m.Subject == Unassigned));
        }

        [Fact]
        public async Task A_move_to_another_teacher_is_told_to_the_first_one()
        {
            var booking = await BookAsync();
            var user = await _db.SeedUserAsync("second@test.com", "x", UserRole.Teacher);
            var second = new TeacherProfile { UserId = user.Id };
            _db.Context.Add(second);
            await _db.Context.SaveChangesAsync();

            await MoveAsync(booking.Id, 8);
            Assert.DoesNotContain(_email.Sent, m => m.Subject == Unassigned);

            await _demos.RescheduleAsync(booking.Id, new RescheduleSessionRequest
            {
                ScheduledStartAtUtc = At(3, 10), ScheduledEndAtUtc = At(3, 10).AddMinutes(30), TeacherProfileId = second.Id,
            });
            Assert.Equal("teacher@test.com", Assert.Single(_email.Sent, m => m.Subject == Unassigned).To);
        }

        [Fact]
        public async Task A_teacher_who_cannot_be_told_does_not_stop_the_cancellation()
        {
            var booking = await BookAsync();
            _email.Fail = true;

            await _sessions.CancelAsync(booking.ClassSessionId!.Value, new CancelSessionRequest { Reason = "Parent cancelled on WhatsApp" });

            Assert.Equal(LeadStatus.Contacted, (await OnlyLeadAsync()).Status);
        }

        // 3. Reading and deleting

        [Fact]
        public async Task The_list_reads_every_demo_in_one_query()
        {
            await BookAsync("Asha", 6);
            await BookAsync("Dev", 8);
            await BookAsync("Mia", 10, "9000000001");
            _queries.Count = 0;

            var leads = await _leads.ListAsync();

            Assert.Equal(1, _queries.Count);
            Assert.Equal(3, leads.Count);
            Assert.All(leads, l => Assert.NotNull(l.DemoAtUtc));
        }

        [Fact]
        public async Task An_edited_lead_keeps_its_demo_in_the_answer()
        {
            var booking = await BookAsync();

            var saved = await _leads.UpdateAsync((await OnlyLeadAsync()).Id, new UpdateLeadRequest { Status = LeadStatus.DemoBooked, Notes = "x" });

            Assert.Equal((booking.Id, At(3), ConversionStatus.DemoScheduled), (saved.DemoBookingId!.Value, saved.DemoAtUtc!.Value, saved.DemoStage!.Value));
        }

        [Fact]
        public async Task Deleting_a_booking_frees_its_enquiry()
        {
            var booking = await BookAsync();

            await _demos.DeleteAsync(booking.Id);

            var lead = await OnlyLeadAsync();
            Assert.Equal((LeadStatus.Contacted, Today), (lead.Status, lead.FollowUpOn!.Value));
            Assert.Null(lead.DemoBookingId);

            var next = await BookAsync("Asha", 8);
            Assert.Equal((lead.Id, next.Id), ((await OnlyLeadAsync()).Id, (await OnlyLeadAsync()).DemoBookingId!.Value));
        }

        [Fact]
        public async Task Deleting_a_lead_keeps_the_booking()
        {
            var booking = await BookAsync();

            await _leads.DeleteAsync((await OnlyLeadAsync()).Id);

            Assert.Empty(await _leads.ListAsync());
            await SetAsync(booking.Id, ConversionStatus.NotInterested);
            Assert.Equal(ConversionStatus.NotInterested, (await _demos.GetAsync(booking.Id)).ConversionStatus);
        }

        private async Task DeleteFamilyAsync()
        {
            var user = await _db.SeedUserAsync("ravi@test.com", "x");
            user.Phone = "9876543210";
            _db.Context.Add(new ParentProfile { UserId = user.Id });
            await _db.Context.SaveChangesAsync();
            await new UserDeletionService(_uow, _audit, new StudentRecordsTests.MemoryStorage()).DeleteParentAsync(user.Id, Guid.NewGuid());
        }

        [Fact]
        public async Task Deleting_a_parent_account_clears_the_childs_name_from_that_family_only()
        {
            var enquiry = await EnquiryAsync("Asha");
            await _leads.UpdateAsync(enquiry.Id, new UpdateLeadRequest
            {
                Notes = "Called, line busy\n[29 Dec 18:00] WhatsApp: Child's name: Asha\nPrefers evenings\n[29 Dec 18:05] WhatsApp: DEMO BOOKED: Fri for Asha",
            });
            await _leads.AddManualAsync(new ManualLeadRequest { Name = "Other", Phone = "9000000001", ChildName = "Mia" });

            await DeleteFamilyAsync();

            var leads = await _leads.ListAsync();
            var ravi = leads.Single(l => l.Name == "Ravi");
            Assert.Equal((null, "Called, line busy\nPrefers evenings"), (ravi.ChildName, ravi.Notes));
            Assert.Equal("Mia", leads.Single(l => l.Name == "Other").ChildName);
        }

        // 4. Staff book from a lead

        [Fact]
        public async Task Staff_book_a_demo_from_a_lead()
        {
            await TeacherAsync();
            var enquiry = await EnquiryAsync();

            var saved = await _leads.BookDemoAsync(enquiry.Id, Demo());

            Assert.Equal((enquiry.Id, LeadStatus.DemoBooked, "Asha", At(3)), (saved.Id, saved.Status, saved.ChildName, saved.DemoAtUtc!.Value));
            var booking = await _demos.GetAsync(saved.DemoBookingId!.Value);
            Assert.Equal(("Ravi", Phone, At(3).AddMinutes(30)), (booking.ParentName, booking.ParentPhone, booking.ScheduledEndAtUtc!.Value));

            await Assert.ThrowsAsync<ConflictException>(() => _leads.BookDemoAsync(enquiry.Id, Demo(hour: 8)));

            var sibling = await _leads.BookDemoAsync(enquiry.Id, Demo("Dev", 8));
            Assert.NotEqual(enquiry.Id, sibling.Id);
            Assert.Equal(("Dev", LeadStatus.DemoBooked), (sibling.ChildName, sibling.Status));
            Assert.Equal(saved.DemoBookingId, (await _leads.ListAsync()).Single(l => l.Id == enquiry.Id).DemoBookingId);
        }

        [Fact]
        public async Task An_enquiry_with_only_an_email_can_be_booked()
        {
            await TeacherAsync();
            var enquiry = await _leads.IntakeAsync(new Lead { Name = "Ravi", Email = "Ravi@Test.com", Phone = "123" });

            var saved = await _leads.BookDemoAsync(enquiry.Id, Demo());

            Assert.Equal((enquiry.Id, LeadStatus.DemoBooked), (saved.Id, saved.Status));
            Assert.Single(await _leads.ListAsync());
        }

        [Fact]
        public async Task A_demo_that_cannot_be_booked_says_why_and_changes_nothing()
        {
            var unreachable = await _leads.IntakeAsync(new Lead { Name = "No contact", Phone = "123", Email = "not-an-email" });
            var enquiry = await EnquiryAsync();

            var error = await Assert.ThrowsAsync<DomainValidationException>(() => _leads.BookDemoAsync(unreachable.Id, Demo()));
            Assert.Contains("no usable phone number or email", error.Message);
            await Assert.ThrowsAsync<NotFoundException>(() => _leads.BookDemoAsync(Guid.NewGuid(), Demo()));
            await Assert.ThrowsAsync<DomainValidationException>(() => _leads.BookDemoAsync(enquiry.Id, Demo(" ")));
            await Assert.ThrowsAsync<DomainValidationException>(() => _leads.BookDemoAsync(enquiry.Id,
                new BookLeadDemoRequest { ChildName = "Asha", StartAtUtc = DateTime.UtcNow.AddHours(-1) }));
            await Assert.ThrowsAsync<DomainValidationException>(() => _leads.BookDemoAsync(enquiry.Id, Demo())); // no teacher at all

            Assert.All(await _leads.ListAsync(), l => Assert.Equal((LeadStatus.New, null), (l.Status, l.DemoBookingId)));
        }

        [Fact]
        public void The_booking_endpoint_needs_the_same_permission_as_booking_a_demo()
        {
            var attributes = typeof(LeadsController).GetMethod(nameof(LeadsController.BookDemo))!.GetCustomAttributes(true);
            var neighbour = typeof(DemoBookingsController).GetMethod(nameof(DemoBookingsController.Create))!.GetCustomAttributes(true);

            string? Policy(object[] all) => all.OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Policy;
            Assert.NotNull(Policy(attributes));
            Assert.Equal(Policy(neighbour), Policy(attributes));
        }
    }
}
