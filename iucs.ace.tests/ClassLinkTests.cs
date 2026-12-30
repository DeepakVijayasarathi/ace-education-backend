using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Sessions;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace iucs.ace.tests
{
    public class ClassLinkTests : IDisposable
    {
        private const string Link = "https://zoom.us/j/123456789?pwd=abc";
        private readonly TestDatabase _db = new();
        private readonly ClassLinkService _service;

        public ClassLinkTests() => _service = new ClassLinkService(_db.UnitOfWork, new AuditLogService(_db.UnitOfWork, _db.CurrentUser),
            null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<ClassLinkService>.Instance);

        public void Dispose() => _db.Dispose();

        private async Task<Guid> AddTeacher()
        {
            var user = await _db.SeedUserAsync($"t-{Guid.NewGuid():N}@test.com", "x", UserRole.Teacher);
            var teacher = new TeacherProfile { UserId = user.Id };
            _db.Context.TeacherProfiles.Add(teacher);
            await _db.Context.SaveChangesAsync();
            return teacher.Id;
        }

        private async Task<Guid> AddBatch(Guid teacherId)
        {
            var course = new Course
            {
                CourseCategory = new CourseCategory { Name = $"Cat-{Guid.NewGuid():N}", DepartmentId = WellKnownDepartments.Phonics },
                Name = "Phonics", Type = CourseType.Group, DurationMinutes = 30, TotalSessions = 50, DepartmentId = WellKnownDepartments.Phonics,
            };
            var batch = new Batch { Name = "Batch", Course = course, TeacherProfileId = teacherId };
            _db.Context.Add(batch);
            await _db.Context.SaveChangesAsync();
            return batch.Id;
        }

        private async Task<ClassSession> AddSession(Guid teacherId, Guid? batchId, DateTime start, SessionStatus status = SessionStatus.Scheduled)
        {
            var session = new ClassSession
            {
                BatchId = batchId, TeacherProfileId = teacherId, Status = status,
                ScheduledStartAtUtc = start, ScheduledEndAtUtc = start.AddMinutes(30),
            };
            _db.Context.ClassSessions.Add(session);
            await _db.Context.SaveChangesAsync();
            return session;
        }

        private Task<string?> LinkOf(ClassSession session) =>
            _db.Context.ClassSessions.AsNoTracking().Where(s => s.Id == session.Id).Select(s => s.MeetingLink).SingleAsync();

        [Fact]
        public async Task Repeating_covers_thirty_days_of_this_batch_and_teacher_only()
        {
            var teacher = await AddTeacher();
            var batch = await AddBatch(teacher);
            var start = DateTime.UtcNow.AddDays(1);
            var before = await AddSession(teacher, batch, start.AddHours(-20));
            var first = await AddSession(teacher, batch, start);
            var later = await AddSession(teacher, batch, start.AddDays(29));
            var tooLate = await AddSession(teacher, batch, start.AddDays(30));
            var cancelled = await AddSession(teacher, batch, start.AddDays(2), SessionStatus.Cancelled);
            var substitute = await AddSession(await AddTeacher(), batch, start.AddDays(3));
            var otherBatch = await AddSession(teacher, await AddBatch(teacher), start.AddDays(4));

            var saved = await _service.SaveAsync(first.Id, new SaveClassLinkRequest { Link = Link, RepeatForBatch = true });

            Assert.Equal(2, saved.ClassCount);
            Assert.Equal(Link, await LinkOf(first));
            Assert.Equal(Link, await LinkOf(later));
            foreach (var untouched in new[] { before, tooLate, cancelled, substitute, otherBatch })
            {
                Assert.Null(await LinkOf(untouched));
            }
        }

        [Fact]
        public async Task Without_repeating_only_the_one_class_changes_and_blank_removes_the_link()
        {
            var teacher = await AddTeacher();
            var batch = await AddBatch(teacher);
            var first = await AddSession(teacher, batch, DateTime.UtcNow.AddDays(1));
            var second = await AddSession(teacher, batch, DateTime.UtcNow.AddDays(2));

            await _service.SaveAsync(first.Id, new SaveClassLinkRequest { Link = " meet.google.com/abc-defg-hij " });
            Assert.Equal("https://meet.google.com/abc-defg-hij", await LinkOf(first));
            Assert.Null(await LinkOf(second));

            await _service.SaveAsync(first.Id, new SaveClassLinkRequest { Link = " " });
            Assert.Null(await LinkOf(first));
            Assert.Null((await _service.GetJoinAsync(first.Id, asHost: true)).Url);
        }

        [Theory]
        [InlineData("javascript:alert(1)")]
        [InlineData("javascript://zoom.us/%0aalert(1)")]
        [InlineData("http://zoom.us/j/1")]
        [InlineData("https://zoom.us@evil.example/j/1")]
        [InlineData("Join Zoom Meeting https://zoom.us/j/1")]
        [InlineData("hello")]
        public async Task Only_a_plain_https_address_is_accepted(string link)
        {
            var session = await AddSession(await AddTeacher(), null, DateTime.UtcNow.AddDays(1));

            await Assert.ThrowsAsync<DomainValidationException>(() => _service.SaveAsync(session.Id, new SaveClassLinkRequest { Link = link }));
        }

        [Fact]
        public async Task A_finished_class_keeps_its_link()
        {
            var session = await AddSession(await AddTeacher(), null, DateTime.UtcNow.AddDays(-1), SessionStatus.Completed);

            await Assert.ThrowsAsync<DomainValidationException>(() => _service.SaveAsync(session.Id, new SaveClassLinkRequest { Link = Link }));
        }

        [Fact]
        public async Task Families_get_the_link_and_the_teacher_only_near_the_time()
        {
            var session = await AddSession(await AddTeacher(), null, DateTime.UtcNow.AddHours(3));
            await _service.SaveAsync(session.Id, new SaveClassLinkRequest { Link = Link });

            Assert.Equal(Link, (await _service.GetJoinAsync(session.Id, asHost: false)).Url);
            await Assert.ThrowsAsync<DomainValidationException>(() => _service.GetJoinAsync(session.Id, asHost: true));
        }

        [Fact]
        public void A_new_teacher_does_not_inherit_the_old_teachers_link()
        {
            var teacher = Guid.NewGuid();
            var session = new ClassSession { TeacherProfileId = teacher, MeetingLink = Link };

            session.AssignTeacher(teacher);
            Assert.Equal(Link, session.MeetingLink);
            session.AssignTeacher(Guid.NewGuid());
            Assert.Null(session.MeetingLink);
        }
    }
}
