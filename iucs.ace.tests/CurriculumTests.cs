using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Xunit;

namespace iucs.ace.tests
{
    public class CurriculumTests : IDisposable
    {
        private readonly TestDatabase _db = new();

        public void Dispose() => _db.Dispose();

        [Fact]
        public async Task Passing_a_level_moves_the_child_up_and_only_their_teacher_can_record_it()
        {
            var teacherUser = await _db.SeedUserAsync("t@test.com", "x", UserRole.Teacher);
            var stranger = await _db.SeedUserAsync("s@test.com", "x", UserRole.Teacher);
            var studentUser = await _db.SeedUserAsync("p@test.com", "x", UserRole.Student);
            var teacher = new TeacherProfile { UserId = teacherUser.Id };
            var category = new CourseCategory { Name = "Cat", DepartmentId = WellKnownDepartments.Phonics };
            var course = new Course { CourseCategory = category, Name = "Phonics", Type = CourseType.Group, DurationMinutes = 30, Price = 1, TotalSessions = 2, DepartmentId = WellKnownDepartments.Phonics };
            var batch = new Batch { Course = course, TeacherProfile = teacher, Name = "B1", Capacity = 5 };
            var child = new Child { StudentProfile = new StudentProfile { UserId = studentUser.Id }, FirstName = "Asha", LastName = "Rao" };
            _db.Context.AddRange(teacher, category, course, batch, new BatchEnrollment { Batch = batch, Child = child });
            await _db.Context.SaveChangesAsync();
            var service = new CurriculumService(_db.UnitOfWork);

            await service.SaveLevelAsync(course.Id, null, new SaveLevelRequest { Name = "Level 1", SortOrder = 1 });
            await service.SaveLevelAsync(course.Id, null, new SaveLevelRequest { Name = "Level 2", SortOrder = 2 });
            var levels = (await service.GetCourseAsync(course.Id, null)).Levels;
            var request = new SaveAssessmentRequest { ChildId = child.Id, LevelId = levels[0].Id, TakenOn = new(2027, 1, 1), Score = 80, Passed = true };

            await Assert.ThrowsAsync<DomainValidationException>(() => service.RecordAssessmentAsync(request, stranger.Id));
            await service.RecordAssessmentAsync(request, teacherUser.Id);

            var progress = Assert.Single(await service.GetForParentAsync(studentUser.Id));
            Assert.Equal(levels[1].Id, progress.CurrentLevelId);
            await Assert.ThrowsAsync<ConflictException>(() => service.DeleteLevelAsync(levels[0].Id));
        }
    }
}
