using System.Text;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Helper;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace iucs.ace.tests
{
    public class TeacherDetailsTests : IDisposable
    {
        private const string Aadhaar = "234512345678";
        private readonly TestDatabase _db = new();
        private readonly StudentRecordsTests.MemoryStorage _storage = new();
        private readonly TeacherDetailsService _service;

        public TeacherDetailsTests() => _service = Service(_db, _storage);

        public void Dispose() => _db.Dispose();

        internal static TeacherDetailsService Service(TestDatabase db, StudentRecordsTests.MemoryStorage storage) => new(
            db.UnitOfWork, storage, new AesGcmPinVault(Options.Create(new PinVaultOptions { Key = "test-key-test-key-test-key-test-key" })),
            new AuditLogService(db.UnitOfWork, db.CurrentUser));

        internal static async Task SubmitAsync(
            TeacherDetailsService service, Action<SubmitTeacherDetailRequest>? change = null, string? token = null, string fileName = "card.pdf", string content = "%PDF-1.4")
        {
            var request = new SubmitTeacherDetailRequest
            {
                FullName = " Disha Shah ", Phone = "98234 00001", City = "Indore", PostalAddress = "12 MG Road", AadhaarNumber = "2345 1234 5678",
                WorkingHours = """[{"day":1,"from":"10:00","to":"13:00"},{"day":1,"from":"16:00","to":"19:00"}]""", Consent = true,
            };
            change?.Invoke(request);
            await service.SubmitAsync(token ?? await service.GetFormTokenAsync(), request, new MemoryStream(Encoding.ASCII.GetBytes(content)), fileName);
        }

        private async Task<TeacherProfile> AddTeacherAsync(string phone)
        {
            var user = await _db.SeedUserAsync($"{Guid.NewGuid():N}@test.com", "x", UserRole.Teacher);
            user.Phone = phone;
            var profile = new TeacherProfile { UserId = user.Id };
            _db.Context.TeacherProfiles.Add(profile);
            await _db.Context.SaveChangesAsync();
            return profile;
        }

        [Fact]
        public async Task A_form_is_stored_encrypted_and_joins_the_teacher_with_that_number()
        {
            var teacher = await AddTeacherAsync("+91 9823400001");
            await SubmitAsync(_service);

            var stored = await _db.Context.TeacherDetails.AsNoTracking().SingleAsync();
            Assert.DoesNotContain(Aadhaar, stored.AadhaarCipher);
            Assert.Equal(teacher.Id, stored.TeacherProfileId);

            var box = Assert.Single(await _service.ListAsync());
            Assert.Equal("Disha Shah", box.FullName);
            Assert.Equal(["10:00", "16:00"], box.WorkingHours.Select(h => h.From));

            var personal = await _service.GetPersonalAsync(box.Id);
            Assert.Equal((Aadhaar, "Indore", (string?)null), (personal.AadhaarNumber, personal.City, personal.GuardianName));
            var card = await _service.OpenAadhaarCardAsync(box.Id);
            Assert.Equal(("application/pdf", "card.pdf"), (card.ContentType, card.FileName));
            // Who looked at the Aadhaar details is on record.
            Assert.Equal(2, await _db.Context.AuditLogs.CountAsync(a => a.EntityName == nameof(TeacherDetail) && a.Action == AuditAction.Access));
        }

        [Fact]
        public async Task An_old_or_wrong_link_is_refused()
        {
            var old = await _service.GetFormTokenAsync();
            Assert.Equal(old, await _service.GetFormTokenAsync());
            await _service.ReplaceFormTokenAsync();

            await Assert.ThrowsAsync<NotFoundException>(() => SubmitAsync(_service, token: old));
            await Assert.ThrowsAsync<NotFoundException>(() => _service.EnsureFormTokenAsync("x"));
            Assert.Empty(_storage.Files);
        }

        [Fact]
        public async Task Bad_answers_are_refused_and_no_file_is_kept()
        {
            Task Refused(Action<SubmitTeacherDetailRequest> change) =>
                Assert.ThrowsAsync<DomainValidationException>(() => SubmitAsync(_service, change));

            await Refused(r => r.Consent = false);
            await Refused(r => r.AadhaarNumber = "12345");
            await Refused(r => r.AadhaarNumber = "0345 1234 5678");
            await Refused(r => r.Phone = "abc");
            await Refused(r => r.WorkingHours = "[]");
            await Refused(r => r.WorkingHours = "not json");
            await Refused(r => r.WorkingHours = "[null]");
            await Refused(r => r.WorkingHours = """[{"day":1,"from":"13:00","to":"10:00"}]""");
            await Refused(r => r.WorkingHours = """[{"day":9,"from":"10:00","to":"13:00"}]""");
            await Assert.ThrowsAsync<DomainValidationException>(() => SubmitAsync(_service, fileName: "card.exe"));
            await Assert.ThrowsAsync<DomainValidationException>(() => SubmitAsync(_service, content: "MZ not a pdf"));
            Assert.Empty(_storage.Files);

            await SubmitAsync(_service);
            await Assert.ThrowsAsync<ConflictException>(() => SubmitAsync(_service));
            Assert.Single(_storage.Files);
        }

        [Fact]
        public async Task An_admin_can_link_a_login_change_hours_and_delete_for_good()
        {
            await SubmitAsync(_service);
            var first = (await _service.ListAsync()).Single();
            Assert.Null(first.TeacherProfileId);
            var teacher = await AddTeacherAsync("9000000009");
            await _service.UpdateAsync(first.Id, new UpdateTeacherDetailRequest { TeacherProfileId = teacher.Id, WorkingHours = [new() { Day = 2, From = "09:00", To = "11:00" }] });
            var updated = (await _service.ListAsync()).Single();
            Assert.Equal((teacher.Id, 2), (updated.TeacherProfileId, updated.WorkingHours.Single().Day));

            await SubmitAsync(_service, r => r.Phone = "9823400002");
            var second = (await _service.ListAsync()).Single(d => d.Id != first.Id);
            await Assert.ThrowsAsync<ConflictException>(() => _service.UpdateAsync(second.Id, new UpdateTeacherDetailRequest { TeacherProfileId = teacher.Id }));

            await _service.DeleteAsync(first.Id);
            Assert.Single(_storage.Files);
            var hidden = await _db.Context.TeacherDetails.IgnoreQueryFilters().AsNoTracking().SingleAsync(d => d.Id == first.Id);
            Assert.True(hidden.IsDeleted);
            Assert.Equal((string.Empty, string.Empty, string.Empty), (hidden.AadhaarCipher, hidden.Phone, hidden.PostalAddress));
            await SubmitAsync(_service); // the same teacher can fill the form again
        }
    }
}
