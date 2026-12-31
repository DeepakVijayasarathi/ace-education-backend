using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace iucs.ace.tests
{
    public class RenewalTests : IDisposable
    {
        private readonly TestDatabase _db = new();

        public void Dispose() => _db.Dispose();

        [Fact]
        public async Task A_batch_running_out_is_due_and_nothing_is_sent_until_switched_on()
        {
            var teacherUser = await _db.SeedUserAsync("t@test.com", "x", UserRole.Teacher);
            var studentUser = await _db.SeedUserAsync("p@test.com", "x", UserRole.Student);
            var teacher = new TeacherProfile { UserId = teacherUser.Id };
            var category = new CourseCategory { Name = "Cat", DepartmentId = WellKnownDepartments.Phonics };
            var course = new Course { CourseCategory = category, Name = "Course", Type = CourseType.Group, DurationMinutes = 30, Price = 1, TotalSessions = 2, DepartmentId = WellKnownDepartments.Phonics };
            var batch = new Batch { Course = course, TeacherProfile = teacher, Name = "B1", Capacity = 5, Status = BatchStatus.Active };
            var child = new Child { StudentProfile = new StudentProfile { UserId = studentUser.Id }, FirstName = "Asha", LastName = "Rao" };
            _db.Context.AddRange(teacher, category, course, batch,
                new BatchEnrollment { Batch = batch, Child = child },
                new ClassSession { Batch = batch, TeacherProfile = teacher, Status = SessionStatus.Completed, ScheduledStartAtUtc = DateTime.UtcNow.AddDays(-2), ScheduledEndAtUtc = DateTime.UtcNow.AddDays(-2) });
            await _db.Context.SaveChangesAsync();

            var audit = new AuditLogService(_db.UnitOfWork, _db.CurrentUser);
            var templates = new EmailTemplateService(_db.UnitOfWork, audit, new MemoryCache(new MemoryCacheOptions()));
            var service = new RenewalService(_db.UnitOfWork, new NotificationService(_db.UnitOfWork, new FakeEmailSender(), templates, NullLogger<NotificationService>.Instance));

            var row = Assert.Single((await service.GetBoardAsync()).Due);
            Assert.Equal(("Asha Rao", "Classes"), (row.ChildName, row.Kind));
            Assert.Equal(0, await service.RemindAutomaticallyAsync());
        }
    }
}
