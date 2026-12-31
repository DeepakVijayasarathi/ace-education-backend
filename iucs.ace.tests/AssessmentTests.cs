using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Assessments;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Xunit;

namespace iucs.ace.tests
{
    public class AssessmentTests : IDisposable
    {
        private readonly TestDatabase _db = new();

        public void Dispose() => _db.Dispose();

        private sealed record Setup(
            Batch Batch, Child Asha, Child Ben, Guid Teacher, Guid Stranger, Guid AshaParent, Guid BenParent);

        private async Task<Setup> SeedAsync()
        {
            var teacherUser = await _db.SeedUserAsync("t@test.com", "x", UserRole.Teacher);
            var stranger = await _db.SeedUserAsync("s@test.com", "x", UserRole.Teacher);
            var p1 = await _db.SeedUserAsync("p1@test.com", "x", UserRole.Student);
            var p2 = await _db.SeedUserAsync("p2@test.com", "x", UserRole.Student);
            var teacher = new TeacherProfile { UserId = teacherUser.Id };
            var category = new CourseCategory { Name = "Cat", DepartmentId = WellKnownDepartments.Phonics };
            var course = new Course { CourseCategory = category, Name = "Phonics", Type = CourseType.Group, DurationMinutes = 30, Price = 1, TotalSessions = 2, DepartmentId = WellKnownDepartments.Phonics };
            var batch = new Batch { Course = course, TeacherProfile = teacher, Name = "B1", Capacity = 5 };
            var asha = new Child { StudentProfile = new StudentProfile { UserId = p1.Id }, FirstName = "Asha", LastName = "Rao" };
            var ben = new Child { StudentProfile = new StudentProfile { UserId = p2.Id }, FirstName = "Ben", LastName = "Das" };
            _db.Context.AddRange(teacher, category, course, batch,
                new BatchEnrollment { Batch = batch, Child = asha }, new BatchEnrollment { Batch = batch, Child = ben });
            await _db.Context.SaveChangesAsync();
            return new Setup(batch, asha, ben, teacherUser.Id, stranger.Id, p1.Id, p2.Id);
        }

        private static SaveExamRequest Exam(Guid batchId) =>
            new() { BatchId = batchId, Title = "Test 1", ScheduledOn = new(2027, 1, 10), MaxMarks = 50 };

        [Fact]
        public async Task Results_are_ranked_graded_and_only_shown_to_the_right_people_once_published()
        {
            var s = await SeedAsync();
            var service = new AssessmentService(_db.UnitOfWork);

            await Assert.ThrowsAsync<NotFoundException>(() => service.SaveExamAsync(null, Exam(s.Batch.Id), s.Stranger));
            var examId = await service.SaveExamAsync(null, Exam(s.Batch.Id), s.Teacher);
            var marks = new List<SaveMarkRequest> { new() { ChildId = s.Asha.Id, Marks = 45 }, new() { ChildId = s.Ben.Id, Marks = 51 } };
            await Assert.ThrowsAsync<DomainValidationException>(() => service.SaveMarksAsync(examId, marks, s.Teacher));
            marks[1].Marks = 30;
            await service.SaveMarksAsync(examId, marks, s.Teacher);

            Assert.Empty((await service.GetChildResultsForParentAsync(s.Asha.Id, s.AshaParent)).ReportCards);
            await service.SetPublishedAsync(examId, true, s.Teacher);

            var card = Assert.Single((await service.GetChildResultsForParentAsync(s.Ben.Id, s.BenParent)).ReportCards);
            Assert.Equal((2, 2, 60m, "B"), (card.Rank, card.RankOutOf, card.Percent, card.Grade));
            await Assert.ThrowsAsync<NotFoundException>(() => service.GetChildResultsForParentAsync(s.Ben.Id, s.AshaParent));
            await Assert.ThrowsAsync<NotFoundException>(() => service.GetRankListAsync(s.Batch.Id, s.Stranger));
            Assert.Equal(s.Asha.Id, (await service.GetRankListAsync(s.Batch.Id, s.Teacher))[0].ChildId);

            await service.SaveGradeBandsAsync([new() { MinPercent = 0, Grade = "Keep going" }, new() { MinPercent = 50, Grade = "Pass" }]);
            Assert.Equal("Pass", (await service.GetRankListAsync(s.Batch.Id, null))[1].Grade);
            await Assert.ThrowsAsync<DomainValidationException>(() => service.SaveGradeBandsAsync([new() { MinPercent = 10, Grade = "A" }]));
        }

        [Fact]
        public async Task A_certificate_verifies_by_code_with_minimal_data_and_shows_revocation()
        {
            var s = await SeedAsync();
            var service = new CertificateService(_db.UnitOfWork);
            var issued = await service.IssueAsync(new IssueCertificateRequest { ChildId = s.Asha.Id, BatchId = s.Batch.Id, Title = "Completion", IssuedOn = new(2027, 2, 1) });

            Assert.Equal(12, issued.Code.Length);
            var check = await service.VerifyAsync(issued.Code.ToLowerInvariant());
            Assert.Equal(("Asha R.", "Phonics", false), (check.StudentName, check.CourseName, check.Revoked));
            await Assert.ThrowsAsync<NotFoundException>(() => service.VerifyAsync("NOSUCHCODE"));
            await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(issued.Id, s.BenParent));
            Assert.Equal(issued.Id, (await service.GetAsync(issued.Id, s.AshaParent)).Id);

            await service.RevokeAsync(issued.Id);
            Assert.True((await service.VerifyAsync(issued.Code)).Revoked);
            await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(issued.Id, s.AshaParent));
        }

        [Fact]
        public async Task Only_the_batch_teacher_can_plan_its_lessons()
        {
            var s = await SeedAsync();
            var service = new LessonPlanService(_db.UnitOfWork);
            var request = new SaveLessonPlanRequest { BatchId = s.Batch.Id, LessonDate = new(2027, 1, 5), Title = "Short a" };

            await Assert.ThrowsAsync<NotFoundException>(() => service.SaveAsync(null, request, s.Stranger));
            var id = await service.SaveAsync(null, request, s.Teacher);
            await Assert.ThrowsAsync<NotFoundException>(() => service.DeleteAsync(id, s.Stranger));

            Assert.Equal("Short a", Assert.Single(await service.ListAsync(s.Batch.Id, null)).Title);
        }
    }
}
