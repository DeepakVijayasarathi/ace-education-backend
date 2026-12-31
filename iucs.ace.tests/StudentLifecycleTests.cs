using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Alumni;
using iucs.ace.application.Dto.Batches;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace iucs.ace.tests
{
    public class StudentLifecycleTests : IDisposable
    {
        private readonly TestDatabase _db = new();
        private readonly BatchService _batches;
        private readonly AlumniService _alumni;
        private readonly StudentHomeService _studentHome;

        public StudentLifecycleTests()
        {
            var auditLog = new AuditLogService(_db.UnitOfWork, _db.CurrentUser);
            var notifications = new NotificationService(
                _db.UnitOfWork, new FakeEmailSender(), new EmailTemplateService(_db.UnitOfWork, auditLog, new MemoryCache(new MemoryCacheOptions())),
                NullLogger<NotificationService>.Instance);
            _batches = new BatchService(_db.UnitOfWork, auditLog, notifications);
            _alumni = new AlumniService(_db.UnitOfWork, auditLog);
            _studentHome = new StudentHomeService(_db.UnitOfWork);
        }

        public void Dispose() => _db.Dispose();

        private async Task<(Child Child, Guid StudentUserId, Batch From, Batch To)> Seed(int toCapacity = 5)
        {
            var studentUser = await _db.SeedUserAsync($"p-{Guid.NewGuid():N}@test.com", "x");
            var teacherUser = await _db.SeedUserAsync($"t-{Guid.NewGuid():N}@test.com", "x", UserRole.Teacher);
            var parent = new StudentProfile { UserId = studentUser.Id };
            var teacher = new TeacherProfile { UserId = teacherUser.Id };
            var category = new CourseCategory { Name = "Phonics", DepartmentId = WellKnownDepartments.Phonics };
            var course = new Course { CourseCategory = category, Name = "Phonics 1", DepartmentId = WellKnownDepartments.Phonics, TotalSessions = 24, DurationMinutes = 45 };
            var child = new Child { StudentProfile = parent, FirstName = "Asha", LastName = "Rao" };
            var from = new Batch { Course = course, TeacherProfile = teacher, Name = "Morning", Capacity = 5 };
            var to = new Batch { Course = course, TeacherProfile = teacher, Name = "Evening", Capacity = toCapacity };
            _db.Context.AddRange(parent, teacher, course, child, from, to);
            _db.Context.BatchEnrollments.Add(new BatchEnrollment { Batch = from, Child = child });
            await _db.Context.SaveChangesAsync();
            return (child, studentUser.Id, from, to);
        }

        private static TransferStudentRequest Move(Child child, Batch from, Batch to, bool cancel = false) => new()
        {
            ChildId = child.Id, FromBatchId = from.Id, ToBatchId = to.Id, Reason = "Timing suits better",
            CancelSourceSessionsIfEmpty = cancel,
        };

        private Task<List<BatchEnrollment>> Enrollments(Guid childId) =>
            _db.Context.BatchEnrollments.AsNoTracking().Where(e => e.ChildId == childId).ToListAsync();

        [Fact]
        public async Task Transfer_moves_the_child_and_keeps_history()
        {
            var (child, _, from, to) = await Seed();

            await _batches.TransferStudentAsync(Move(child, from, to));

            var rows = await Enrollments(child.Id);
            Assert.Equal(EnrollmentStatus.Withdrawn, rows.Single(e => e.BatchId == from.Id).Status);
            Assert.Equal(EnrollmentStatus.Active, rows.Single(e => e.BatchId == to.Id).Status);
            var history = Assert.Single(await _batches.ListTransfersAsync(child.Id));
            Assert.Equal(("Morning", "Evening", "Timing suits better"), (history.FromBatchName, history.ToBatchName, history.Reason));
        }

        [Fact]
        public async Task Transfer_to_a_full_batch_changes_nothing()
        {
            var (child, _, from, to) = await Seed(toCapacity: 0);

            await Assert.ThrowsAsync<DomainValidationException>(() => _batches.TransferStudentAsync(Move(child, from, to)));

            Assert.Equal(EnrollmentStatus.Active, Assert.Single(await Enrollments(child.Id)).Status);
        }

        [Fact]
        public async Task Transfer_can_cancel_the_emptied_batch_classes()
        {
            var (child, _, from, to) = await Seed();
            var start = DateTime.UtcNow.AddDays(2);
            _db.Context.ClassSessions.Add(new ClassSession
            {
                BatchId = from.Id, TeacherProfileId = from.TeacherProfileId, ScheduledStartAtUtc = start, ScheduledEndAtUtc = start.AddHours(1),
            });
            await _db.Context.SaveChangesAsync();

            await _batches.TransferStudentAsync(Move(child, from, to, cancel: true));

            Assert.Equal(SessionStatus.Cancelled, (await _db.Context.ClassSessions.AsNoTracking().SingleAsync()).Status);
        }

        [Fact]
        public async Task Alumni_leaves_batches_is_searchable_and_can_rejoin()
        {
            var (child, _, _, _) = await Seed();

            await _alumni.MarkAsync(new MarkAlumniRequest { ChildId = child.Id, Status = AlumniStatus.PassedOut });

            Assert.False((await _db.Context.Children.AsNoTracking().SingleAsync()).IsActive);
            Assert.Equal(EnrollmentStatus.Completed, Assert.Single(await Enrollments(child.Id)).Status);
            Assert.Single(await _alumni.ListAsync("asha", null));
            Assert.Empty(await _alumni.ListAsync("nobody", null));
            Assert.Contains("Asha Rao", await _alumni.ExportCsvAsync(null, AlumniStatus.PassedOut));
            await Assert.ThrowsAsync<ConflictException>(() => _alumni.MarkAsync(new MarkAlumniRequest { ChildId = child.Id }));

            await _alumni.RestoreAsync(child.Id);

            Assert.True((await _db.Context.Children.AsNoTracking().SingleAsync()).IsActive);
            Assert.Empty(await _alumni.ListAsync(null, null));
        }

        [Fact]
        public async Task Stars_are_only_the_childs_own_and_only_for_their_parent()
        {
            var (child, studentUserId, from, _) = await Seed();
            var mine = new ClassSession { BatchId = from.Id, TeacherProfileId = from.TeacherProfileId };
            var elsewhere = new ClassSession { TeacherProfileId = from.TeacherProfileId };
            _db.Context.ClassSessions.AddRange(mine, elsewhere);
            _db.Context.StudentAwards.AddRange(
                new StudentAward { ClassSessionId = mine.Id, ParticipantName = "Asha Rao", Kind = AwardKind.Star, Points = 2 },
                new StudentAward { ClassSessionId = elsewhere.Id, ParticipantName = "Asha Rao", Kind = AwardKind.Star, Points = 7 });
            await _db.Context.SaveChangesAsync();

            Assert.Equal(2, (await _studentHome.GetStarsAsync(studentUserId, child.Id)).Stars);
            await Assert.ThrowsAsync<NotFoundException>(() => _studentHome.GetStarsAsync(Guid.NewGuid(), child.Id));
        }
    }
}
