using System.Reflection;
using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.api.Controllers;
using iucs.ace.api.Services;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Assessments;
using iucs.ace.application.Dto.Enrollment;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Assessments;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace iucs.ace.tests
{
    public class IssueAndResubmitTests : IDisposable
    {
        private readonly TestDatabase _db = new();

        public void Dispose() => _db.Dispose();

        private sealed record Setup(Batch Batch, TeacherProfile Teacher, ParentProfile Parent, Child Child);

        private async Task<Setup> SeedAsync()
        {
            var teacherUser = await _db.SeedUserAsync("t@test.com", "x", UserRole.Teacher);
            var parentUser = await _db.SeedUserAsync("p@test.com", "x");
            var teacher = new TeacherProfile { UserId = teacherUser.Id };
            var parent = new ParentProfile { UserId = parentUser.Id };
            var category = new CourseCategory { Name = "Cat", DepartmentId = WellKnownDepartments.Phonics };
            var course = new Course { CourseCategory = category, Name = "Phonics", Type = CourseType.Group, DurationMinutes = 30, Price = 1, TotalSessions = 20, DepartmentId = WellKnownDepartments.Phonics };
            var batch = new Batch { Course = course, TeacherProfile = teacher, Name = "B1", Capacity = 5 };
            var child = new Child { ParentProfile = parent, FirstName = "Asha", LastName = "Rao" };
            _db.Context.AddRange(teacher, category, course, batch, new BatchEnrollment { Batch = batch, Child = child });
            await _db.Context.SaveChangesAsync();
            return new Setup(batch, teacher, parent, child);
        }

        // ---- Certificates ----

        private static IssueCertificateRequest Certificate(Setup s, string title = "Completion", int day = 1) =>
            new() { ChildId = s.Child.Id, BatchId = s.Batch.Id, Title = title, IssuedOn = new DateOnly(2026, 2, day) };

        [Fact]
        public async Task The_same_certificate_is_refused_until_the_first_is_revoked()
        {
            var s = await SeedAsync();
            var service = new CertificateService(_db.UnitOfWork);
            var first = await service.IssueAsync(Certificate(s));

            var error = await Assert.ThrowsAsync<ConflictException>(() => service.IssueAsync(Certificate(s, " completion ")));
            Assert.Contains(first.Code, error.Message);
            await Assert.ThrowsAsync<ConflictException>(() => service.IssueAsync(Certificate(s, day: 2))); // created today too
            await service.IssueAsync(Certificate(s, "Star reader"));

            await service.RevokeAsync(first.Id);
            await service.IssueAsync(Certificate(s));
        }

        [Fact]
        public async Task An_earlier_days_certificate_blocks_only_the_same_date()
        {
            var s = await SeedAsync();
            var service = new CertificateService(_db.UnitOfWork);
            var first = await service.IssueAsync(Certificate(s));
            var yesterday = IstTime.StartOfDayUtc(IstTime.Today).AddMinutes(-1); // 23:59 IST
            await _db.Context.Set<Certificate>().Where(c => c.Id == first.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.CreatedAtUtc, yesterday));

            await Assert.ThrowsAsync<ConflictException>(() => service.IssueAsync(Certificate(s)));
            await service.IssueAsync(Certificate(s, day: 2));
        }

        /// <summary>The first save loses to another request, whose certificate the retry then finds.</summary>
        private sealed class RacingUnitOfWork(IUnitOfWork inner, Func<Certificate> rival) : IUnitOfWork
        {
            public int Attempts;

            public IRepository<TEntity> Repository<TEntity>() where TEntity : BaseEntity => inner.Repository<TEntity>();

            public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
                Attempts == 1 ? throw new FakeSerializationFailure() : inner.SaveChangesAsync(cancellationToken);

            public Task<TResult> ExecuteInSerializableTransactionAsync<TResult>(
                Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken = default) =>
                inner.ExecuteInSerializableTransactionAsync(async ct =>
                {
                    if (++Attempts == 2)
                    {
                        await inner.Repository<Certificate>().AddAsync(rival(), ct);
                        await inner.SaveChangesAsync(ct);
                    }

                    return await operation(ct);
                }, cancellationToken);
        }

        [Fact]
        public async Task Two_simultaneous_requests_issue_one_certificate()
        {
            var s = await SeedAsync();
            var racing = new RacingUnitOfWork(_db.UnitOfWork, () => new Certificate
            {
                ChildId = s.Child.Id, BatchId = s.Batch.Id, Title = "Completion", Code = "RIVALRIVAL23",
                ChildName = "Asha Rao", CourseName = "Phonics", IssuedOn = new DateOnly(2026, 2, 1),
            });

            var error = await Assert.ThrowsAsync<ConflictException>(() => new CertificateService(racing).IssueAsync(Certificate(s)));

            Assert.Equal(2, racing.Attempts);
            Assert.Contains("RIVALRIVAL23", error.Message);
        }

        // ---- Enrolment resubmission ----

        private static string Answers(string name) =>
            $$"""{"childName":"{{name}}","dob":"2019-01-01","grade":"1","courseInterest":"Phonics"}""";

        private EnrollmentService Enrollment() => new(_db.UnitOfWork, new AuditLogService(_db.UnitOfWork, _db.CurrentUser), null!, null!, null!);

        private async Task<EnrollmentForm> SeedFormAsync(Setup s, string name, EnrollmentFormStatus status = EnrollmentFormStatus.Rejected, Guid? childId = null)
        {
            var form = new EnrollmentForm { ParentProfileId = s.Parent.Id, ChildId = childId, FormDataJson = Answers(name), Status = status };
            _db.Context.Add(form);
            await _db.Context.SaveChangesAsync();
            return form;
        }

        private Task<Dictionary<Guid, EnrollmentForm>> StoredFormsAsync() =>
            _db.Context.Set<EnrollmentForm>().AsNoTracking().ToDictionaryAsync(f => f.Id);

        [Fact]
        public async Task Resubmitting_changes_exactly_the_named_form()
        {
            var s = await SeedAsync();
            var one = await SeedFormAsync(s, "One");
            var two = await SeedFormAsync(s, "Two");
            foreach (var (target, other) in new[] { (two, one), (one, two) })
            {
                var before = (await StoredFormsAsync())[other.Id];
                var result = await Enrollment().SubmitAsync(s.Parent.UserId, new SubmitEnrollmentFormRequest { FormDataJson = Answers("Fixed"), FormId = target.Id });

                var stored = await StoredFormsAsync();
                Assert.Equal(target.Id, result.Id);
                Assert.Equal((Answers("Fixed"), EnrollmentFormStatus.Submitted), (stored[target.Id].FormDataJson, stored[target.Id].Status));
                Assert.Equal((before.FormDataJson, before.Status), (stored[other.Id].FormDataJson, stored[other.Id].Status));
                Assert.Equal(2, stored.Count);
            }
        }

        [Fact]
        public async Task Only_the_callers_own_rejected_form_can_be_named()
        {
            var s = await SeedAsync();
            var rejected = await SeedFormAsync(s, "One");
            var submitted = await SeedFormAsync(s, "Two", EnrollmentFormStatus.Submitted);
            var forChild = await SeedFormAsync(s, "Asha", childId: s.Child.Id);
            var strangerUser = await _db.SeedUserAsync("other@test.com", "x");
            _db.Context.Add(new ParentProfile { UserId = strangerUser.Id });
            await _db.Context.SaveChangesAsync();
            SubmitEnrollmentFormRequest Request(Guid formId, Guid? childId = null) => new() { FormDataJson = Answers("X"), FormId = formId, ChildId = childId };

            await Assert.ThrowsAsync<NotFoundException>(() => Enrollment().SubmitAsync(strangerUser.Id, Request(rejected.Id)));
            await Assert.ThrowsAsync<NotFoundException>(() => Enrollment().SubmitAsync(s.Parent.UserId, Request(Guid.NewGuid())));
            await Assert.ThrowsAsync<ConflictException>(() => Enrollment().SubmitAsync(s.Parent.UserId, Request(submitted.Id)));
            await Assert.ThrowsAsync<DomainValidationException>(() => Enrollment().SubmitAsync(s.Parent.UserId, Request(rejected.Id, s.Child.Id)));
            Assert.DoesNotContain((await StoredFormsAsync()).Values, f => f.FormDataJson == Answers("X"));

            await Enrollment().SubmitAsync(s.Parent.UserId, Request(forChild.Id, s.Child.Id));
            Assert.Equal(s.Child.Id, (await StoredFormsAsync())[forChild.Id].ChildId);
        }

        [Fact]
        public async Task Without_a_form_id_a_rejected_form_is_still_reused()
        {
            var s = await SeedAsync();
            var rejected = await SeedFormAsync(s, "One");
            var request = new SubmitEnrollmentFormRequest { FormDataJson = Answers("Fixed") };

            Assert.Equal(rejected.Id, (await Enrollment().SubmitAsync(s.Parent.UserId, request)).Id);
            Assert.NotEqual(rejected.Id, (await Enrollment().SubmitAsync(s.Parent.UserId, request)).Id);
        }

        // ---- Payout breakdown month ----

        [Fact]
        public async Task The_payout_breakdown_lists_unattended_classes_by_indian_month()
        {
            var s = await SeedAsync();
            var midnight = new DateTime(2025, 12, 31, 18, 30, 0, DateTimeKind.Utc); // 1 Jan 2026, 00:00 IST
            foreach (var start in new[] { midnight.AddMinutes(-1), midnight })
            {
                var session = new ClassSession
                {
                    BatchId = s.Batch.Id, TeacherProfileId = s.Teacher.Id, Status = SessionStatus.Completed,
                    ScheduledStartAtUtc = start, ScheduledEndAtUtc = start.AddMinutes(30), MeetingRoomId = $"r-{start.Minute}",
                };
                _db.Context.AddRange(session, new ClassSessionEventLog
                {
                    ClassSession = session, EventType = ClassSessionEventType.StudentNoShow, OccurredAtUtc = start,
                });
            }

            await _db.Context.SaveChangesAsync();
            var service = new ClientReportsService(_db.UnitOfWork);

            Assert.Equal(midnight.AddMinutes(-1), Assert.Single((await service.GetMyPayoutBreakdownAsync(s.Teacher.UserId, 2025, 12)).Lines).Date);
            Assert.Equal(midnight, Assert.Single((await service.GetMyPayoutBreakdownAsync(s.Teacher.UserId, 2026, 1)).Lines).Date);
            var current = await service.GetMyPayoutBreakdownAsync(s.Teacher.UserId, null, null);
            Assert.Equal((IstTime.Today.Year, IstTime.Today.Month), (current.PeriodYear, current.PeriodMonth));
        }

        // ---- Background jobs ----

        /// <summary>Fails while one class is being saved, after its changes are already staged.</summary>
        private sealed class FailingAuditLog(AuditLogService inner, Guid failFor, Exception failure, List<string?> order) : IAuditLogService
        {
            public Task StageAsync(AuditAction action, string entityName, string? entityId = null, string? changesJson = null, CancellationToken cancellationToken = default)
            {
                order.Add(entityId);
                return entityId == failFor.ToString() ? throw failure : inner.StageAsync(action, entityName, entityId, changesJson, cancellationToken);
            }

            public Task<application.Dto.Common.PagedResult<application.Dto.Audit.AuditLogDto>> ListAsync(
                string? entityName, AuditAction? action, int page, int pageSize, Guid? restrictToActorId = null, CancellationToken cancellationToken = default) =>
                inner.ListAsync(entityName, action, page, pageSize, restrictToActorId, cancellationToken);
        }

        [Fact]
        public async Task A_class_on_its_own_link_is_completed_when_the_teacher_forgets_to_end_it()
        {
            var s = await SeedAsync();
            async Task<ClassSession> AddAsync(double hoursAgo, string? link)
            {
                var start = DateTime.UtcNow.AddHours(-hoursAgo);
                var session = new ClassSession
                {
                    TeacherProfileId = s.Teacher.Id, Type = SessionType.Demo, Status = SessionStatus.InProgress, MeetingLink = link,
                    ScheduledStartAtUtc = start, ScheduledEndAtUtc = start.AddMinutes(30), ActualStartAtUtc = start,
                };
                _db.Context.Add(session);
                _db.Context.Add(new SessionAttendance
                {
                    ClassSession = session, ParticipantType = ParticipantType.Teacher, TeacherProfileId = s.Teacher.Id, JoinedAtUtc = start,
                });
                await _db.Context.SaveChangesAsync();
                return session;
            }

            var forgotten = await AddAsync(5, "https://meet.google.com/abc-defg-hij");
            var justOver = await AddAsync(2, "https://meet.google.com/abc-defg-hij");
            var stillInClassroom = await AddAsync(8, null);

            var services = new ServiceCollection();
            services.AddScoped(_ => _db.CreateConcurrentSession().UnitOfWork);
            services.AddScoped<ISessionService>(sp =>
            {
                var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
                var audit = new AuditLogService(unitOfWork, _db.CurrentUser);
                var notifications = new NotificationService(
                    unitOfWork, new FakeEmailSender(), new EmailTemplateService(unitOfWork, audit, new MemoryCache(new MemoryCacheOptions())),
                    NullLogger<NotificationService>.Instance);
                return new SessionService(
                    unitOfWork, audit, new PayoutService(unitOfWork, audit, notifications, new ConfigurationBuilder().Build()), notifications, _db.CurrentUser,
                    new FakeJitsiTokenService(), new ClassSessionEventLogService(unitOfWork), new FakeTokenService(), new ClassroomPresenceTracker());
            });
            await using var provider = services.BuildServiceProvider();
            using var job = new AbandonedClassCompletionBackgroundService(
                provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AbandonedClassCompletionBackgroundService>.Instance);
            await (Task)job.GetType().GetMethod("RunCycleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(job, [CancellationToken.None])!;

            var stored = await _db.Context.ClassSessions.AsNoTracking().ToDictionaryAsync(x => x.Id);
            Assert.Equal((SessionStatus.Completed, (DateTime?)forgotten.ScheduledEndAtUtc), (stored[forgotten.Id].Status, stored[forgotten.Id].ActualEndAtUtc));
            Assert.Equal(SessionStatus.InProgress, stored[justOver.Id].Status);
            Assert.Equal(SessionStatus.InProgress, stored[stillInClassroom.Id].Status);
            Assert.Equal(forgotten.Id, Assert.Single(await _db.Context.PayoutItems.AsNoTracking().ToListAsync()).ClassSessionId);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task One_failing_class_neither_stops_the_job_nor_leaves_changes_for_the_next(bool abandonedJob, bool timeout)
        {
            var s = await SeedAsync();
            var sessions = new List<ClassSession>();
            for (var i = 0; i < 2; i++)
            {
                var start = DateTime.UtcNow.AddHours(-5 + i);
                var session = new ClassSession
                {
                    TeacherProfileId = s.Teacher.Id, Type = SessionType.Demo, MeetingRoomId = $"room-{i}",
                    Status = abandonedJob ? SessionStatus.InProgress : SessionStatus.Scheduled,
                    ScheduledStartAtUtc = start, ScheduledEndAtUtc = start.AddMinutes(30),
                };
                _db.Context.Add(session);
                if (abandonedJob)
                {
                    _db.Context.Add(new SessionAttendance
                    {
                        ClassSession = session, ParticipantType = ParticipantType.Teacher, TeacherProfileId = s.Teacher.Id,
                        JoinedAtUtc = start, LeftAtUtc = start.AddMinutes(30),
                    });
                }

                await _db.Context.SaveChangesAsync();
                sessions.Add(session);
            }

            var order = new List<string?>();
            Exception failure = timeout ? new TaskCanceledException("timed out") : new InvalidOperationException("boom");
            var services = new ServiceCollection();
            services.AddScoped(_ => _db.CreateConcurrentSession().UnitOfWork);
            services.AddScoped<ISessionService>(sp =>
            {
                var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
                var plain = new AuditLogService(unitOfWork, _db.CurrentUser);
                var notifications = new NotificationService(
                    unitOfWork, new FakeEmailSender(), new EmailTemplateService(unitOfWork, plain, new MemoryCache(new MemoryCacheOptions())),
                    NullLogger<NotificationService>.Instance);
                return new SessionService(
                    unitOfWork, new FailingAuditLog(plain, sessions[0].Id, failure, order),
                    new PayoutService(unitOfWork, plain, notifications, new ConfigurationBuilder().Build()), notifications, _db.CurrentUser,
                    new FakeJitsiTokenService(), new ClassSessionEventLogService(unitOfWork), new FakeTokenService(), new ClassroomPresenceTracker());
            });
            await using var provider = services.BuildServiceProvider();
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            using BackgroundService job = abandonedJob
                ? new AbandonedClassCompletionBackgroundService(scopes, NullLogger<AbandonedClassCompletionBackgroundService>.Instance)
                : new NoShowDetectionBackgroundService(scopes, NullLogger<NoShowDetectionBackgroundService>.Instance);

            // One cycle, awaited: started as a service there is no telling when it has finished.
            await (Task)job.GetType().GetMethod("RunCycleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(job, [CancellationToken.None])!;

            Assert.Equal(sessions.Select(x => x.Id.ToString()), order);
            var stored = await _db.Context.ClassSessions.AsNoTracking().OrderBy(x => x.ScheduledStartAtUtc).Select(x => x.Status).ToListAsync();
            Assert.Equal(abandonedJob
                ? [SessionStatus.InProgress, SessionStatus.Completed]
                : [SessionStatus.Scheduled, SessionStatus.TeacherNoShow], stored);
            Assert.Equal(sessions[1].Id, Assert.Single(await _db.Context.PayoutItems.AsNoTracking().ToListAsync()).ClassSessionId);
        }

        // ---- Write permissions ----

        [Theory]
        [InlineData(typeof(ExpensesController), PermissionModule.BillingFinance)]
        [InlineData(typeof(ScholarshipsController), PermissionModule.BillingFinance)]
        [InlineData(typeof(PaymentPromisesController), PermissionModule.BillingFinance)]
        [InlineData(typeof(BatchTransfersController), PermissionModule.CourseBatchManagement)]
        [InlineData(typeof(CertificatesController), PermissionModule.CourseBatchManagement)]
        [InlineData(typeof(StaffAttendanceController), PermissionModule.UserManagement)]
        [InlineData(typeof(AlumniController), PermissionModule.UserManagement)]
        [InlineData(typeof(AccountDeletionController), PermissionModule.UserManagement)]
        [InlineData(typeof(StudentRecordsController), PermissionModule.Admission)]
        public void Every_office_write_needs_more_than_view(Type controller, PermissionModule module)
        {
            // Raised by the family or teacher about their own account, not by the office.
            string[] ownRequests = ["me", "public"];
            var writes = controller.GetMethods()
                .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>().Select(a => (Method: m, Route: a)))
                .Where(x => !x.Route.HttpMethods.Contains("GET"))
                .Where(x => controller != typeof(AccountDeletionController) || !ownRequests.Contains(x.Route.Template))
                .ToList();

            Assert.NotEmpty(writes);
            Assert.All(writes, x =>
            {
                var policy = Assert.Single(x.Method.GetCustomAttributes<HasPermissionAttribute>()).Policy;
                Assert.StartsWith($"{HasPermissionAttribute.PolicyPrefix}{module}:", policy);
                Assert.False(policy!.EndsWith($":{PermissionAction.View}"), x.Method.Name);
            });
        }

        [Fact]
        public async Task A_view_only_sub_admin_cannot_change_exams()
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.Role, nameof(UserRole.SubAdmin)),
                new Claim(JwtTokenService.PermissionClaimType, $"{PermissionModule.CourseBatchManagement}:{PermissionAction.View}"),
            ], "test"));
            var controller = new AssessmentsController(new AssessmentService(_db.UnitOfWork))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } },
            };

            Assert.IsNotType<ForbidResult>((await controller.Batches(default)).Result);
            Assert.IsType<ForbidResult>(await controller.AddExam(new SaveExamRequest(), default));
            Assert.IsType<ForbidResult>(await controller.EditExam(Guid.NewGuid(), new SaveExamRequest(), default));
            Assert.IsType<ForbidResult>(await controller.DeleteExam(Guid.NewGuid(), default));
            Assert.IsType<ForbidResult>(await controller.Publish(Guid.NewGuid(), true, default));
            Assert.IsType<ForbidResult>(await controller.SaveMarks(Guid.NewGuid(), [], default));
            Assert.Equal($"perm:{PermissionModule.CourseBatchManagement}:{PermissionAction.Edit}",
                typeof(AssessmentsController).GetMethod(nameof(AssessmentsController.SaveGrades))!.GetCustomAttribute<HasPermissionAttribute>()!.Policy);
        }
    }
}
