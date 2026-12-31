using System.Text;
using iucs.ace.api.Services;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Admission;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace iucs.ace.tests
{
    public class StudentRecordsTests : IDisposable
    {
        internal sealed class MemoryStorage : IFileStorage
        {
            public readonly Dictionary<string, byte[]> Files = new();

            public async Task<StoredFile> StoreAsync(Stream content, string originalFileName, CancellationToken cancellationToken = default)
            {
                using var buffer = new MemoryStream();
                await content.CopyToAsync(buffer, cancellationToken);
                var key = Guid.NewGuid().ToString("N") + Path.GetExtension(originalFileName);
                Files[key] = buffer.ToArray();
                return new StoredFile { RelativePath = key, SizeBytes = buffer.Length };
            }

            public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
            {
                Files.Remove(relativePath);
                return Task.CompletedTask;
            }

            public Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default) =>
                Task.FromResult<Stream?>(Files.TryGetValue(relativePath, out var bytes) ? new MemoryStream(bytes) : null);
        }

        private readonly TestDatabase _db = new();
        private readonly MemoryStorage _storage = new();
        private readonly StudentRecordsService _service;

        public StudentRecordsTests() => _service = new StudentRecordsService(
            _db.UnitOfWork, _storage, new StudentIdCardPdfGenerator(), new AuditLogService(_db.UnitOfWork, _db.CurrentUser));

        public void Dispose() => _db.Dispose();

        private static MemoryStream Pdf() => new(Encoding.ASCII.GetBytes("%PDF-1.4 test"));

        private async Task<(Guid StudentUserId, Child Child)> AddChild(string name = "Asha")
        {
            var user = await _db.SeedUserAsync($"p-{Guid.NewGuid():N}@test.com", "x");
            var profile = new StudentProfile { UserId = user.Id };
            _db.Context.StudentProfiles.Add(profile);
            var child = new Child { StudentProfileId = profile.Id, FirstName = name, LastName = "Rao", DateOfBirth = new DateOnly(2018, 4, 2) };
            _db.Context.Children.Add(child);
            await _db.Context.SaveChangesAsync();
            return (user.Id, child);
        }

        private Task<DocumentRequirementDto> AddRequirement(string name = "Birth certificate") =>
            _service.SaveRequirementAsync(null, new SaveDocumentRequirementRequest { Name = name });

        [Fact]
        public async Task The_list_shows_age_course_teacher_and_batch_type()
        {
            var (_, child) = await AddChild();
            var (_, waiting) = await AddChild("Ben");
            var teacherUser = await _db.SeedUserAsync("t@test.com", "x", UserRole.Teacher);
            var teacher = new TeacherProfile { UserId = teacherUser.Id };
            var category = new CourseCategory { Name = "Cat", DepartmentId = WellKnownDepartments.Phonics };
            Batch In(string course, CourseType type, BatchStatus status) => new()
            {
                Course = new Course { CourseCategory = category, Name = course, Type = type, DepartmentId = WellKnownDepartments.Phonics, TotalSessions = 8, DurationMinutes = 30 },
                TeacherProfile = teacher, Name = course, Capacity = 1, Status = status,
            };
            _db.Context.AddRange(
                new BatchEnrollment { Batch = In("Phonics", CourseType.Individual, BatchStatus.Active), ChildId = child.Id },
                new BatchEnrollment { Batch = In("Old course", CourseType.Group, BatchStatus.Dormant), ChildId = child.Id });
            await _db.Context.SaveChangesAsync();

            var rows = await _service.ListStudentsAsync();

            var row = rows.Single(r => r.ChildId == child.Id);
            Assert.Equal(("Phonics", "Personal"), (row.Courses, row.BatchType));
            Assert.Equal($"{teacherUser.FirstName} {teacherUser.LastName}".Trim(), row.Teachers);
            Assert.Equal(AgeInYears.From(new DateOnly(2018, 4, 2)), row.Age);
            Assert.Null(rows.Single(r => r.ChildId == waiting.Id).Courses);
        }

        [Fact]
        public void Age_goes_up_on_the_birthday()
        {
            var today = IstTime.Today;
            Assert.Equal(6, AgeInYears.From(today.AddYears(-6)));
            Assert.Equal(5, AgeInYears.From(today.AddYears(-6).AddDays(1)));
            Assert.Null(AgeInYears.From(null));
            Assert.Null(AgeInYears.From(today.AddDays(1)));
        }

        [Fact]
        public async Task Numbers_are_sequential_per_year_and_never_change()
        {
            var (_, first) = await AddChild();
            var (_, second) = await AddChild("Ben");
            var (_, third) = await AddChild("Chi");

            Assert.Equal("ACE-2026-0001", await AdmissionNumbers.EnsureAsync(_db.UnitOfWork, first.Id, 2026));
            Assert.Equal("ACE-2026-0002", await AdmissionNumbers.EnsureAsync(_db.UnitOfWork, second.Id, 2026));
            Assert.Equal("ACE-2027-0001", await AdmissionNumbers.EnsureAsync(_db.UnitOfWork, third.Id, 2027));
            Assert.Equal("ACE-2026-0001", await AdmissionNumbers.EnsureAsync(_db.UnitOfWork, first.Id, 2027));
        }

        [Fact]
        public async Task The_database_refuses_a_duplicate_number()
        {
            _db.Context.Set<AdmissionNumber>().Add(new AdmissionNumber { ChildId = Guid.NewGuid(), Year = 2026, Sequence = 1, Number = "ACE-2026-0001" });
            _db.Context.Set<AdmissionNumber>().Add(new AdmissionNumber { ChildId = Guid.NewGuid(), Year = 2026, Sequence = 1, Number = "ACE-2026-0001" });

            await Assert.ThrowsAsync<DbUpdateException>(() => _db.Context.SaveChangesAsync());
        }

        [Fact]
        public async Task Backfill_numbers_only_students_without_one()
        {
            var (_, first) = await AddChild();
            await AddChild("Ben");
            await _service.AssignNumberAsync(first.Id);

            Assert.Equal(1, await _service.BackfillNumbersAsync());
            Assert.Equal(0, await _service.BackfillNumbersAsync());
            Assert.All(await _service.ListStudentsAsync(), s => Assert.NotNull(s.AdmissionNumber));
        }

        [Theory]
        [InlineData("virus.exe", "MZ")]
        [InlineData("fake.pdf", "<html>")]
        public async Task Unsafe_or_disguised_files_are_refused(string fileName, string content)
        {
            var (parent, child) = await AddChild();
            var requirement = await AddRequirement();

            await Assert.ThrowsAsync<DomainValidationException>(() => _service.UploadForParentAsync(
                parent, child.Id, requirement.Id, new MemoryStream(Encoding.ASCII.GetBytes(content)), fileName));
            Assert.Empty(_storage.Files);
        }

        [Fact]
        public async Task Oversized_files_are_refused()
        {
            var (parent, child) = await AddChild();
            var requirement = await AddRequirement();
            var bytes = new byte[StudentRecordsService.MaxFileBytes + 1];
            Encoding.ASCII.GetBytes("%PDF").CopyTo(bytes, 0);

            await Assert.ThrowsAsync<DomainValidationException>(() => _service.UploadForParentAsync(
                parent, child.Id, requirement.Id, new MemoryStream(bytes), "big.pdf"));
        }

        [Fact]
        public async Task Another_parent_cannot_see_upload_or_print_for_the_child()
        {
            var (parent, child) = await AddChild();
            var (stranger, _) = await AddChild("Ben");
            var requirement = await AddRequirement();
            var record = await _service.UploadForParentAsync(parent, child.Id, requirement.Id, Pdf(), "birth.pdf");
            var documentId = record.Items.Single().Document!.Id;

            await Assert.ThrowsAsync<NotFoundException>(() => _service.OpenDocumentForParentAsync(stranger, documentId));
            await Assert.ThrowsAsync<NotFoundException>(() => _service.UploadForParentAsync(stranger, child.Id, requirement.Id, Pdf(), "x.pdf"));
            await Assert.ThrowsAsync<NotFoundException>(() => _service.GenerateIdCardForParentAsync(stranger, child.Id));
            Assert.DoesNotContain(await _service.ListForParentAsync(stranger), r => r.ChildId == child.Id);
        }

        [Fact]
        public async Task Rejected_can_be_replaced_but_verified_cannot_be_by_the_parent()
        {
            var (parent, child) = await AddChild();
            var requirement = await AddRequirement();
            var record = await _service.UploadForParentAsync(parent, child.Id, requirement.Id, Pdf(), "blurry.pdf");
            var documentId = record.Items.Single().Document!.Id;

            await Assert.ThrowsAsync<DomainValidationException>(() =>
                _service.ReviewAsync(documentId, new ReviewStudentDocumentRequest { Approve = false }));
            await _service.ReviewAsync(documentId, new ReviewStudentDocumentRequest { Approve = false, Reason = "Blurry" });
            Assert.Equal(1, (await _service.ListStudentsAsync()).Single().Missing);

            record = await _service.UploadForParentAsync(parent, child.Id, requirement.Id, Pdf(), "clear.pdf");
            var replacement = record.Items.Single().Document!;
            Assert.Equal(StudentDocumentStatus.Pending, replacement.Status);
            await _service.ReviewAsync(replacement.Id, new ReviewStudentDocumentRequest { Approve = true });

            await Assert.ThrowsAsync<ConflictException>(() =>
                _service.UploadForParentAsync(parent, child.Id, requirement.Id, Pdf(), "again.pdf"));
        }

        [Fact]
        public async Task A_replaced_document_file_is_deleted()
        {
            var (parent, child) = await AddChild();
            var requirement = await AddRequirement();
            await _service.UploadForParentAsync(parent, child.Id, requirement.Id, Pdf(), "old.pdf");
            var oldKey = _storage.Files.Keys.Single();

            await _service.UploadForParentAsync(parent, child.Id, requirement.Id, Pdf(), "new.pdf");

            Assert.NotEqual(oldKey, _storage.Files.Keys.Single());
        }

        [Fact]
        public async Task Hard_deleting_a_child_or_parent_deletes_their_document_files()
        {
            var deletion = new UserDeletionService(
                _db.UnitOfWork, new AuditLogService(_db.UnitOfWork, _db.CurrentUser), _storage);
            var requirement = await AddRequirement();
            var (parent, child) = await AddChild();
            var (otherParent, other) = await AddChild("Ben");
            await _service.UploadForParentAsync(parent, child.Id, requirement.Id, Pdf(), "a.pdf");
            await _service.UploadForParentAsync(otherParent, other.Id, requirement.Id, Pdf(), "b.pdf");

            await deletion.DeleteStudentAsync(child.Id, Guid.NewGuid());
            Assert.Single(_storage.Files);

            var user = await _db.Context.Users.SingleAsync(u => u.Id == otherParent);
            user.Role = UserRole.Student;
            await _db.Context.SaveChangesAsync();
            await deletion.DeleteParentAsync(otherParent, Guid.NewGuid());
            Assert.Empty(_storage.Files);
        }

        [Fact]
        public async Task The_id_card_needs_a_number_and_is_a_pdf()
        {
            var (parent, child) = await AddChild();
            await Assert.ThrowsAsync<DomainValidationException>(() => _service.GenerateIdCardForParentAsync(parent, child.Id));

            await _service.AssignNumberAsync(child.Id);
            var card = await _service.GenerateIdCardForParentAsync(parent, child.Id);

            var header = new byte[4];
            await card.Content.ReadExactlyAsync(header);
            Assert.Equal("%PDF", Encoding.ASCII.GetString(header));
        }
    }
}
