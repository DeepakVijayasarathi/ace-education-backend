using System.Security.Claims;
using iucs.ace.api.Controllers;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.application.Dto.Payouts;
using iucs.ace.application.Dto.Resources;
using iucs.ace.application.Dto.Sessions;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Payouts;
using iucs.ace.domain.Entities.Resources;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace iucs.ace.tests
{
    public class PayoutPeriodAndFileTests : IDisposable
    {
        private sealed class MemoryStorage : IFileStorage
        {
            public readonly HashSet<string> Files = [];
            public int Stored;

            public Task<StoredFile> StoreAsync(Stream content, string originalFileName, CancellationToken cancellationToken = default)
            {
                Stored++;
                var key = NewKey(Path.GetExtension(originalFileName));
                Files.Add(key);
                return Task.FromResult(new StoredFile { RelativePath = key, SizeBytes = content.Length });
            }

            public Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);

            public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
            {
                Files.Remove(relativePath);
                return Task.CompletedTask;
            }

            public string Seed(string extension = ".mp4")
            {
                var key = NewKey(extension);
                Files.Add(key);
                return key;
            }

            private static string NewKey(string extension) => $"{Guid.NewGuid():N}{extension}";
        }

        /// <summary>Loses the first attempt the way PostgreSQL does when two payout changes collide.</summary>
        private sealed class CollidingAuditLog(AuditLogService inner) : IAuditLogService
        {
            public int Failures = 1;

            public Task StageAsync(AuditAction action, string entityName, string? entityId = null, string? changesJson = null, CancellationToken cancellationToken = default) =>
                Failures-- > 0 ? throw new FakeSerializationFailure() : inner.StageAsync(action, entityName, entityId, changesJson, cancellationToken);

            public Task<application.Dto.Common.PagedResult<application.Dto.Audit.AuditLogDto>> ListAsync(
                string? entityName, AuditAction? action, int page, int pageSize, Guid? restrictToActorId = null, CancellationToken cancellationToken = default) =>
                inner.ListAsync(entityName, action, page, pageSize, restrictToActorId, cancellationToken);
        }

        private static readonly DateTime LastUtcEvening = new(2025, 12, 31, 18, 30, 0, DateTimeKind.Utc); // 1 Jan 2026, 00:00 IST

        private readonly TestDatabase _db = new();
        private readonly FakeEmailSender _email = new();
        private readonly MemoryStorage _storage = new();

        public void Dispose() => _db.Dispose();

        private AuditLogService Audit(IUnitOfWork? unitOfWork = null) => new(unitOfWork ?? _db.UnitOfWork, _db.CurrentUser);

        private NotificationService Notifications(IUnitOfWork unitOfWork) => new(
            unitOfWork, _email,
            new EmailTemplateService(unitOfWork, Audit(unitOfWork), new MemoryCache(new MemoryCacheOptions())),
            NullLogger<NotificationService>.Instance);

        private PayoutService Payouts(IUnitOfWork? unitOfWork = null, IAuditLogService? audit = null)
        {
            unitOfWork ??= _db.UnitOfWork;
            return new(unitOfWork, audit ?? Audit(unitOfWork), Notifications(unitOfWork), new ConfigurationBuilder().Build());
        }

        private SessionService Sessions(IAuditLogService? audit = null) => new(
            _db.UnitOfWork, audit ?? Audit(), Payouts(), Notifications(_db.UnitOfWork), _db.CurrentUser, new FakeJitsiTokenService(),
            new ClassSessionEventLogService(_db.UnitOfWork), new FakeTokenService(), new ClassroomPresenceTracker(), _storage);

        private ResourceService Resources() => new(_db.UnitOfWork, Audit(), _storage);

        private async Task<ClassSession> SeedSessionAsync(DateTime startUtc, TeacherProfile? teacher = null, bool attended = true)
        {
            if (teacher is null)
            {
                var user = await _db.SeedUserAsync($"t-{Guid.NewGuid():N}@test.com", "x", UserRole.Teacher);
                teacher = new TeacherProfile { UserId = user.Id };
                _db.Context.Add(teacher);
                _db.Context.Add(new PayoutRate { TeacherProfile = teacher, RatePerMinute = 10, EffectiveFrom = new DateOnly(2020, 1, 1), IsActive = true });
                _db.CurrentUser.UserId = user.Id;
            }

            var session = new ClassSession
            {
                TeacherProfileId = teacher.Id,
                Type = SessionType.Demo,
                ScheduledStartAtUtc = startUtc,
                ScheduledEndAtUtc = startUtc.AddMinutes(30),
                MeetingRoomId = $"room-{Guid.NewGuid():N}",
            };
            _db.Context.Add(session);
            if (attended)
            {
                _db.Context.Add(new SessionAttendance
                {
                    ClassSessionId = session.Id,
                    ParticipantType = ParticipantType.Teacher,
                    TeacherProfileId = teacher.Id,
                    JoinedAtUtc = startUtc,
                    LeftAtUtc = startUtc.AddMinutes(30),
                });
            }

            await _db.Context.SaveChangesAsync();
            return session;
        }

        private Task<TeacherProfile> TeacherOf(ClassSession session) => _db.Context.TeacherProfiles.SingleAsync(t => t.Id == session.TeacherProfileId);

        private Task<List<Payout>> StoredPayoutsAsync() =>
            _db.Context.Payouts.AsNoTracking().Include(p => p.Items).OrderBy(p => p.PeriodYear).ThenBy(p => p.PeriodMonth).ToListAsync();

        [Theory]
        [InlineData(2025, 12, "2025-11-30T18:30:00Z", "2025-12-31T18:30:00Z")]
        [InlineData(2026, 1, "2025-12-31T18:30:00Z", "2026-01-31T18:30:00Z")]
        [InlineData(2026, 3, "2026-02-28T18:30:00Z", "2026-03-31T18:30:00Z")]
        [InlineData(2028, 2, "2028-01-31T18:30:00Z", "2028-02-29T18:30:00Z")]
        public void An_indian_month_covers_all_of_its_days(int year, int month, string start, string end)
        {
            var bounds = IstTime.MonthUtc(year, month);

            Assert.Equal(DateTimeOffset.Parse(start).UtcDateTime, bounds.StartUtc);
            Assert.Equal(DateTimeOffset.Parse(end).UtcDateTime, bounds.EndUtc);
            Assert.Equal(DateTimeKind.Utc, bounds.EndUtc.Kind);
            Assert.Equal(new DateOnly(year, month, 1), IstTime.DateOf(bounds.StartUtc));
            Assert.Equal(month, IstTime.DateOf(bounds.EndUtc.AddTicks(-1)).Month);
        }

        [Fact]
        public async Task Cash_received_on_the_last_days_of_a_month_is_listed_in_that_month()
        {
            var staff = await _db.SeedUserAsync("counselor@test.com", "x", UserRole.AdmissionTeam);
            var service = new StaffPayoutService(_db.UnitOfWork, Audit());
            DateOnly[] days = [new(2025, 3, 1), new(2025, 3, 28), new(2025, 3, 29), new(2025, 3, 30), new(2025, 3, 31), new(2025, 12, 31)];
            foreach (var day in days)
            {
                await service.AddManualCollectionAsync(new AddManualCollectionRequest { UserId = staff.Id, Amount = 100, CollectedOn = day });
            }

            Assert.Equal(5, (await service.ListManualCollectionsAsync(staff.Id, 2025, 3)).Count);
            Assert.Empty(await service.ListManualCollectionsAsync(staff.Id, 2025, 4));
            Assert.Single(await service.ListManualCollectionsAsync(staff.Id, 2025, 12));
            Assert.Empty(await service.ListManualCollectionsAsync(staff.Id, 2026, 1));
        }

        [Fact]
        public async Task Percentage_salary_counts_the_indian_month_and_leaves_a_frozen_month_alone()
        {
            var staff = await _db.SeedUserAsync("percent@test.com", "x", UserRole.AdmissionTeam);
            var thisMonth = new DateOnly(IstTime.Today.Year, IstTime.Today.Month, 1);
            var last = thisMonth.AddMonths(-1);
            var frozenMonth = thisMonth.AddMonths(-2);
            _db.Context.Add(new StaffCompensationSetting
            {
                UserId = staff.Id, EffectiveFrom = frozenMonth, Basis = CompensationBasis.PercentOfMonthlyCollection, CollectionPercentage = 10,
            });
            _db.Context.Add(new StaffPayout
            {
                UserId = staff.Id, PeriodYear = frozenMonth.Year, PeriodMonth = frozenMonth.Month,
                Basis = CompensationBasis.PercentOfMonthlyCollection, Amount = 777, Status = StaffPayoutStatus.Paid,
            });
            var (start, end) = IstTime.MonthUtc(last.Year, last.Month);
            foreach (var (at, amount) in new[] { (start.AddMinutes(-1), 10_000m), (start, 20_000m), (end.AddMinutes(-1), 40_000m), (end, 80_000m) })
            {
                _db.Context.Add(new ManualCollection { UserId = staff.Id, Amount = amount, CollectedAtUtc = at });
            }

            await _db.Context.SaveChangesAsync();

            var earnings = await new StaffPayoutService(_db.UnitOfWork, Audit()).GetEarningsAsync(staff.Id);

            Assert.Equal(80_000m, earnings.CurrentMonth.CollectionAmountRaw);
            Assert.Equal(60_000m, earnings.History[0].CollectionAmountRaw);
            Assert.Equal(6_000m, earnings.History[0].Amount);
            Assert.Equal(777m, earnings.History[1].Amount);
            Assert.Equal(StaffPayoutStatus.Paid, earnings.History[1].Status);
        }

        [Fact]
        public async Task A_class_belongs_to_the_salary_month_and_rate_of_its_indian_date()
        {
            var december = await SeedSessionAsync(LastUtcEvening.AddMinutes(-1)); // 31 Dec, 23:59 IST
            var teacher = await TeacherOf(december);
            var january = await SeedSessionAsync(LastUtcEvening, teacher);
            _db.Context.Add(new PayoutRate { TeacherProfileId = teacher.Id, RatePerMinute = 20, EffectiveFrom = new DateOnly(2026, 1, 1), IsActive = true });
            await _db.Context.SaveChangesAsync();

            await Sessions().CompleteAbandonedAsync(december.Id, december.ScheduledEndAtUtc);
            await Sessions().CompleteAbandonedAsync(january.Id, january.ScheduledEndAtUtc);

            var payouts = await StoredPayoutsAsync();
            Assert.Equal([(2025, 12, 300m), (2026, 1, 600m)], payouts.Select(p => (p.PeriodYear, p.PeriodMonth, p.TotalAmount)));
        }

        [Fact]
        public async Task A_class_completed_after_finalizing_rolls_forward_even_when_the_job_still_tracks_the_open_payout()
        {
            var first = await SeedSessionAsync(new DateTime(2026, 1, 10, 6, 0, 0, DateTimeKind.Utc));
            var second = await SeedSessionAsync(new DateTime(2026, 1, 11, 6, 0, 0, DateTimeKind.Utc), await TeacherOf(first));
            var job = Sessions();
            await job.CompleteAbandonedAsync(first.Id, first.ScheduledEndAtUtc);
            var payoutId = (await StoredPayoutsAsync()).Single().Id;

            var (adminContext, adminUnitOfWork) = _db.CreateConcurrentSession();
            using (adminContext)
            {
                await Payouts(adminUnitOfWork).FinalizeAsync(payoutId);
            }

            await job.CompleteAbandonedAsync(second.Id, second.ScheduledEndAtUtc);

            var payouts = await StoredPayoutsAsync();
            Assert.Equal([(1, PayoutStatus.Finalized, 300m, 1), (2, PayoutStatus.Pending, 300m, 1)],
                payouts.Select(p => (p.PeriodMonth, p.Status, p.TotalAmount, p.Items.Count)));
        }

        [Theory]
        [InlineData(50)]
        [InlineData(-300)] // exactly cancels the next class, so the final total equals the stale one
        public async Task A_class_completed_after_an_admin_edit_keeps_that_edit_in_the_total(int adjustment)
        {
            var first = await SeedSessionAsync(new DateTime(2026, 1, 10, 6, 0, 0, DateTimeKind.Utc));
            var second = await SeedSessionAsync(new DateTime(2026, 1, 11, 6, 0, 0, DateTimeKind.Utc), await TeacherOf(first));
            var job = Sessions();
            await job.CompleteAbandonedAsync(first.Id, first.ScheduledEndAtUtc);
            var payoutId = (await StoredPayoutsAsync()).Single().Id;

            var (adminContext, adminUnitOfWork) = _db.CreateConcurrentSession();
            using (adminContext)
            {
                await Payouts(adminUnitOfWork).AddItemAsync(payoutId, new AddPayoutItemRequest { Amount = adjustment, Reason = "Correction" });
            }

            await job.CompleteAbandonedAsync(second.Id, second.ScheduledEndAtUtc);

            var payout = (await StoredPayoutsAsync()).Single();
            Assert.Equal(600m + adjustment, payout.TotalAmount);
            Assert.Equal(payout.Items.Sum(i => i.Amount), payout.TotalAmount);
        }

        [Fact]
        public async Task Finalize_and_mark_paid_retry_a_collision_and_send_one_email_each()
        {
            var session = await SeedSessionAsync(new DateTime(2026, 1, 10, 6, 0, 0, DateTimeKind.Utc));
            await Sessions().CompleteAbandonedAsync(session.Id, session.ScheduledEndAtUtc);
            var payoutId = (await StoredPayoutsAsync()).Single().Id;
            _email.Sent.Clear();

            await Payouts(audit: new CollidingAuditLog(Audit())).FinalizeAsync(payoutId);
            Assert.Single(_email.Sent);
            await Assert.ThrowsAsync<DomainValidationException>(() => Payouts().FinalizeAsync(payoutId));
            Assert.Single(_email.Sent);

            await Payouts(audit: new CollidingAuditLog(Audit())).MarkPaidAsync(payoutId);
            await Assert.ThrowsAsync<DomainValidationException>(() => Payouts().MarkPaidAsync(payoutId));
            Assert.Equal(2, _email.Sent.Count);

            var payout = (await StoredPayoutsAsync()).Single();
            Assert.Equal((PayoutStatus.Paid, 300m), (payout.Status, payout.TotalAmount));
            Assert.NotNull(payout.EmailSentAtUtc);
        }

        [Fact]
        public async Task A_completion_that_collides_is_redone_once_with_one_payout_line()
        {
            var session = await SeedSessionAsync(new DateTime(2026, 1, 10, 6, 0, 0, DateTimeKind.Utc));

            var result = await Sessions(new CollidingAuditLog(Audit())).CompleteAbandonedAsync(session.Id, session.ScheduledEndAtUtc);

            Assert.Equal(SessionStatus.Completed, result.Status);
            var payout = (await StoredPayoutsAsync()).Single();
            Assert.Equal((300m, 1), (payout.TotalAmount, payout.Items.Count));
        }

        [Fact]
        public async Task A_no_show_that_fails_part_way_saves_nothing_and_alerts_nobody()
        {
            await _db.SeedUserAsync("admin@test.com", "x", UserRole.Admin);
            var session = await SeedSessionAsync(new DateTime(2026, 1, 10, 6, 0, 0, DateTimeKind.Utc));

            await Assert.ThrowsAnyAsync<Exception>(() => Sessions(new CollidingAuditLog(Audit()) { Failures = 99 })
                .MarkNoShowSystemAsync(session.Id, NoShowParty.Teacher, "auto"));

            Assert.Equal(SessionStatus.Scheduled, (await _db.Context.ClassSessions.AsNoTracking().SingleAsync()).Status);
            Assert.Empty(await StoredPayoutsAsync());
            Assert.Empty(_email.Sent);

            _db.Context.ChangeTracker.Clear();
            await Sessions(new CollidingAuditLog(Audit())).MarkNoShowSystemAsync(session.Id, NoShowParty.Teacher, "auto");
            Assert.Single(_email.Sent);
            Assert.Equal(-300m, Assert.Single((await StoredPayoutsAsync()).Single().Items).Amount);
            Assert.Single(await _db.Context.Set<ClassSessionEventLog>().AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task Recordings_are_filtered_by_the_indian_day()
        {
            var starts = new[] { LastUtcEvening.AddMinutes(-1), LastUtcEvening, LastUtcEvening.AddDays(1).AddMinutes(-1), LastUtcEvening.AddDays(1) };
            foreach (var start in starts)
            {
                var session = await SeedSessionAsync(start);
                _db.Context.Add(new SessionRecording { ClassSessionId = session.Id, StorageUrl = "https://video.example/x.mp4" });
            }

            await _db.Context.SaveChangesAsync();

            var page = await Sessions().ListAllRecordingsAsync(1, 20, new DateOnly(2026, 1, 1), null);

            Assert.Equal(starts[1..3], page.Items.Select(r => r.ScheduledStartAtUtc).Order());
        }

        private SessionsController Controller(Guid userId) => new(Sessions(), _storage, null!, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test")),
                },
            },
        };

        private static IFormFile Upload(string name, byte[] content, string contentType = "application/pdf") =>
            new FormFile(new MemoryStream(content), 0, content.Length, "file", name) { Headers = new HeaderDictionary(), ContentType = contentType };

        private static readonly byte[] Pdf = "%PDF-1.7\n"u8.ToArray();

        [Fact]
        public async Task A_deck_is_stored_only_for_its_own_teacher_and_only_when_it_is_a_real_pdf()
        {
            var session = await SeedSessionAsync(DateTime.UtcNow.AddDays(1));
            var owner = (await TeacherOf(session)).UserId;
            var other = await _db.SeedUserAsync("other@test.com", "x", UserRole.Teacher);

            await Assert.ThrowsAsync<ForbiddenException>(() => Controller(other.Id).UploadPresentation(session.Id, Upload("a.pdf", Pdf), default));
            await Assert.ThrowsAsync<NotFoundException>(() => Controller(owner).UploadPresentation(Guid.NewGuid(), Upload("a.pdf", Pdf), default));
            Assert.IsType<BadRequestObjectResult>((await Controller(owner).UploadPresentation(session.Id, Upload("a.pdf", "<html>"u8.ToArray()), default)).Result);
            Assert.IsType<BadRequestObjectResult>((await Controller(owner).UploadPresentation(session.Id, Upload("a.pdf", "%PD"u8.ToArray()), default)).Result);
            Assert.Equal(0, _storage.Stored);

            Assert.IsType<OkObjectResult>((await Controller(owner).UploadPresentation(session.Id, Upload("a.pdf", Pdf), default)).Result);
            var first = Assert.Single(_storage.Files);
            Assert.IsType<OkObjectResult>((await Controller(owner).UploadPresentation(session.Id, Upload("b.pdf", Pdf), default)).Result);
            Assert.NotEqual(first, Assert.Single(_storage.Files));
        }

        [Fact]
        public async Task A_failed_save_removes_the_new_upload_and_keeps_the_current_deck()
        {
            var session = await SeedSessionAsync(DateTime.UtcNow.AddDays(1));
            var other = await _db.SeedUserAsync("other@test.com", "x", UserRole.Teacher);
            var current = _storage.Seed(".pdf");
            _db.Context.Add(new SessionPresentation { ClassSessionId = session.Id, StorageUrl = current, OriginalFileName = "a.pdf" });
            await _db.Context.SaveChangesAsync();

            await Assert.ThrowsAsync<ForbiddenException>(() => Sessions().UploadPresentationAsync(session.Id, other.Id, _storage.Seed(".pdf"), "b.pdf"));
            Assert.Equal(current, Assert.Single(_storage.Files));

            // The key of a deck that is in use survives even a failed upload naming it.
            await Assert.ThrowsAsync<ForbiddenException>(() => Sessions().UploadPresentationAsync(session.Id, other.Id, current, "b.pdf"));
            Assert.Single(_storage.Files);
        }

        [Fact]
        public async Task Resource_uploads_are_refused_before_storing_and_cleaned_up_after_a_failed_save()
        {
            var session = await SeedSessionAsync(DateTime.UtcNow.AddDays(1));
            var owner = (await TeacherOf(session)).UserId;
            var controller = new ResourcesController(Resources(), _storage, null!) { ControllerContext = Controller(owner).ControllerContext };
            var missingCourse = new CreateResourceRequest { Title = "A", CourseId = Guid.NewGuid() };

            await Assert.ThrowsAsync<NotFoundException>(() => controller.Upload(missingCourse, Upload("a.pdf", Pdf), default));
            await Assert.ThrowsAsync<ForbiddenException>(() =>
                controller.UploadMine(new CreateResourceRequest { Title = "A", BatchId = Guid.NewGuid() }, Upload("a.pdf", Pdf), default));
            Assert.Equal(0, _storage.Stored);

            await Assert.ThrowsAsync<NotFoundException>(() => Resources().CreateAsync(missingCourse, _storage.Seed(".pdf"), null, 1));
            await Assert.ThrowsAsync<ForbiddenException>(() => Resources().CreateForTeacherUserAsync(
                owner, new CreateResourceRequest { Title = "A" }, _storage.Seed(".pdf"), null, 1));
            Assert.Empty(_storage.Files);

            Assert.IsType<CreatedAtActionResult>((await controller.Upload(new CreateResourceRequest { Title = "A" }, Upload("a.pdf", Pdf), default)).Result);
            Assert.Single(_storage.Files);
        }

        [Fact]
        public async Task A_shared_recording_file_goes_only_with_its_last_user()
        {
            var session = await SeedSessionAsync(DateTime.UtcNow.AddDays(-1));
            var key = _storage.Seed();
            var recording = new SessionRecording { ClassSessionId = session.Id, StorageUrl = key };
            _db.Context.Add(recording);
            await _db.Context.SaveChangesAsync();
            var resource = await Resources().CreateFromRecordingAsync(new AddRecordingResourceRequest { RecordingId = recording.Id });

            await Sessions().DeleteRecordingAsync(session.Id, recording.Id);
            Assert.Contains(key, _storage.Files);

            await Resources().DeleteAsync(resource.Id);
            Assert.Empty(_storage.Files);
        }

        [Fact]
        public async Task Deleting_keeps_external_files_unknown_paths_and_files_linked_by_full_url()
        {
            var session = await SeedSessionAsync(DateTime.UtcNow.AddDays(-1));
            var owner = (await TeacherOf(session)).UserId;
            var linked = _storage.Seed();
            var alone = _storage.Seed();
            string[] urls = [$"https://video.example/{_storage.Seed()}", "folder/class.mp4", linked, alone];
            _storage.Files.Add(urls[0]);
            _storage.Files.Add(urls[1]);
            _db.Context.Add(new Resource { Title = "Linked", FileUrl = $"https://files.example/{linked}" });
            var recordings = urls.Select(u => new PersonalRoomRecording { OwnerId = owner, StorageUrl = u }).ToList();
            _db.Context.AddRange(recordings);
            await _db.Context.SaveChangesAsync();

            foreach (var recording in recordings)
            {
                await Sessions().DeletePersonalRoomRecordingAsync(owner, recording.Id);
            }

            Assert.All(urls[..3], u => Assert.Contains(u, _storage.Files));
            Assert.DoesNotContain(alone, _storage.Files);
        }

        [Theory]
        [InlineData("+91 98765 43210", true)]
        [InlineData("098765-43210", true)]
        [InlineData("(98) 765.432.10 home", true)]
        [InlineData("9876543210", true)]
        [InlineData("98765432101", false)] // same digits in order, but another number
        [InlineData("9876543201", false)]
        public async Task A_phone_number_matches_however_it_was_typed(string saved, bool same)
        {
            var leads = new LeadService(_db.UnitOfWork);
            await leads.AddManualAsync(new ManualLeadRequest { Name = "Asha", Phone = saved });

            var error = await Record.ExceptionAsync(() => leads.AddManualAsync(new ManualLeadRequest { Name = "Other", Phone = "+919876543210" }));

            Assert.Equal(same, error is ConflictException);
            Assert.Equal(same ? 1 : 2, await _db.Context.Set<domain.Entities.Marketing.Lead>().CountAsync());
        }

        [Fact]
        public async Task The_leaderboard_totals_stars_and_lists_each_badge_once_in_the_order_earned()
        {
            var session = await SeedSessionAsync(DateTime.UtcNow);
            async Task Award(string name, AwardKind kind, string? label, int points, Guid? sessionId)
            {
                _db.Context.Add(new StudentAward { ParticipantName = name, Kind = kind, Label = label, Points = points, ClassSessionId = sessionId });
                await _db.Context.SaveChangesAsync();
                await Task.Delay(5); // CreatedAtUtc is stamped on save
            }

            await Award("Asha", AwardKind.Star, null, 2, session.Id);
            await Award("Asha", AwardKind.Badge, "Zebra", 9, session.Id);
            await Award("Asha", AwardKind.Milestone, "Apple", 0, session.Id);
            await Award("Asha", AwardKind.Badge, "Zebra", 9, session.Id);
            await Award("Ben", AwardKind.Star, null, 5, null);
            await Award("Chitra", AwardKind.Badge, "Kind", 1, session.Id);
            var service = new GamificationService(_db.UnitOfWork, Sessions());

            var all = await service.GetLeaderboardAsync(null, 2);
            Assert.Equal([("Ben", 5), ("Asha", 2)], all.Select(e => (e.ParticipantName, e.Stars)));
            Assert.Empty(all[0].Badges);
            Assert.Equal(["Zebra", "Apple"], all[1].Badges);

            var one = await service.GetLeaderboardAsync(session.Id, 10);
            Assert.Equal([("Asha", 2), ("Chitra", 0)], one.Select(e => (e.ParticipantName, e.Stars)));
        }
    }
}
