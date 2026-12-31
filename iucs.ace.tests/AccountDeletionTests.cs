using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Helper;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Communication;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace iucs.ace.tests
{
    public class AccountDeletionTests : IDisposable
    {
        private readonly TestDatabase _db = new();
        private readonly BcryptPasswordHasher _hasher = new();
        private readonly StudentRecordsTests.MemoryStorage _storage = new();
        private readonly AccountDeletionService _service;
        private readonly Guid _admin = Guid.NewGuid();

        public AccountDeletionTests()
        {
            var audit = new AuditLogService(_db.UnitOfWork, _db.CurrentUser);
            _service = new AccountDeletionService(_db.UnitOfWork, new UserDeletionService(_db.UnitOfWork, audit, _storage), _hasher, audit,
                TeacherDetailsTests.Service(_db, _storage));
        }

        public void Dispose() => _db.Dispose();

        private Task<User> Seed(string email, UserRole role) => _db.SeedUserAsync(email, _hasher.Hash("1234"), role);

        private Task<MyAccountDeletionDto> Request(Guid userId, string pin = "1234") =>
            _service.RequestAsync(userId, new CreateAccountDeletionRequest { Pin = pin });

        private Task FromWeb(string identifier) => _service.RequestFromWebAsync(new PublicAccountDeletionRequest { Identifier = identifier });

        private async Task<Guid> OnlyRequestId() => (await _service.ListAsync()).Single().Id;

        [Fact]
        public async Task A_wrong_pin_creates_nothing()
        {
            var parent = await Seed("p@test.com", UserRole.Student);

            await Assert.ThrowsAsync<DomainValidationException>(() => Request(parent.Id, "9999"));
            Assert.Empty(await _service.ListAsync());
        }

        [Theory]
        [InlineData(UserRole.Admin)]
        [InlineData(UserRole.SubAdmin)]
        public async Task Staff_accounts_cannot_request_it(UserRole role)
        {
            var user = await Seed("a@test.com", role);

            await Assert.ThrowsAsync<ForbiddenException>(() => Request(user.Id));
        }

        [Fact]
        public async Task A_request_can_be_cancelled_and_is_not_duplicated()
        {
            var parent = await Seed("p@test.com", UserRole.Student);
            await Request(parent.Id);
            await Request(parent.Id);
            await FromWeb("P@test.com");
            Assert.Single(await _service.ListAsync());

            await _service.CancelAsync(parent.Id);

            Assert.Equal(AccountDeletionStatus.Cancelled, (await _service.GetMineAsync(parent.Id))!.Status);
            var id = await OnlyRequestId();
            await Assert.ThrowsAsync<DomainValidationException>(() => _service.ApproveAsync(id, _admin));
        }

        [Fact]
        public async Task The_web_form_accepts_unknown_contacts_without_saying_so()
        {
            var parent = await Seed("p@test.com", UserRole.Student);
            parent.Phone = "+91 98765 43210";
            await _db.Context.SaveChangesAsync();
            await Seed("boss@test.com", UserRole.Admin);

            await FromWeb("098765 43210");
            await FromWeb("nobody@test.com");
            await FromWeb("boss@test.com");

            var list = await _service.ListAsync();
            Assert.Equal(3, list.Count);
            Assert.Equal(UserRole.Student, list.Single(r => r.AccountRole != null).AccountRole);
            var unmatched = list.First(r => r.AccountRole == null);
            await Assert.ThrowsAsync<DomainValidationException>(() => _service.ApproveAsync(unmatched.Id, _admin));
        }

        [Fact]
        public async Task Approving_a_parent_deletes_the_family_and_keeps_only_financial_copies()
        {
            var parent = await Seed("p@test.com", UserRole.Student);
            var profile = new StudentProfile { UserId = parent.Id };
            var child = new Child { StudentProfile = profile, FirstName = "Asha", LastName = "Rao" };
            _db.Context.Children.Add(child);
            await _db.Context.SaveChangesAsync();
            _db.Context.Invoices.Add(new Invoice
            {
                InvoiceNumber = "INV-1", StudentProfile = profile, ChildId = child.Id, Amount = 100, Currency = "INR",
                PaymentAccount = new PaymentAccount { Name = "Main", DepartmentId = WellKnownDepartments.Phonics, GatewayProvider = "razorpay", GatewayAccountRef = "acc" },
                DepartmentId = WellKnownDepartments.Phonics,
            });
            _db.Context.SupportTickets.Add(new SupportTicket { StudentUserId = parent.Id, ChildId = child.Id, Subject = "Help" });
            await _db.Context.SaveChangesAsync();
            await Request(parent.Id);
            var id = await OnlyRequestId();
            Assert.NotEmpty((await _service.PreviewAsync(id)).Items);

            await _service.ApproveAsync(id, _admin);

            _db.Context.ChangeTracker.Clear();
            Assert.False(await _db.Context.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == parent.Id));
            Assert.False(await _db.Context.Children.IgnoreQueryFilters().AnyAsync());
            var copies = await _db.Context.DataDeletionLogs.ToListAsync();
            Assert.Equal(["Child", "Invoice", "User"], copies.Select(c => c.TableName).Order());
            Assert.DoesNotContain("p@test.com", string.Concat(copies.Select(c => c.DataJson)));
            var request = (await _service.ListAsync()).Single();
            Assert.Equal(AccountDeletionStatus.Completed, request.Status);
            Assert.Empty(request.Contact);
        }

        [Fact]
        public async Task Approving_a_teacher_removes_sign_in_and_contact_details_once_classes_are_moved()
        {
            var user = await Seed("t@test.com", UserRole.Teacher);
            var teacher = new TeacherProfile { UserId = user.Id, Bio = "Bio" };
            _db.Context.TeacherProfiles.Add(teacher);
            var session = new ClassSession
            {
                TeacherProfileId = teacher.Id, Type = SessionType.Demo,
                ScheduledStartAtUtc = DateTime.UtcNow.AddDays(1), ScheduledEndAtUtc = DateTime.UtcNow.AddDays(1).AddHours(1),
            };
            _db.Context.ClassSessions.Add(session);
            await _db.Context.SaveChangesAsync();
            await TeacherDetailsTests.SubmitAsync(TeacherDetailsTests.Service(_db, _storage));
            (await _db.Context.TeacherDetails.SingleAsync()).TeacherProfileId = teacher.Id;
            await _db.Context.SaveChangesAsync();
            await Request(user.Id);
            var id = await OnlyRequestId();
            await Assert.ThrowsAsync<DomainValidationException>(() => _service.ApproveAsync(id, _admin));

            session.Status = SessionStatus.Cancelled;
            await _db.Context.SaveChangesAsync();
            await _service.ApproveAsync(id, _admin);

            _db.Context.ChangeTracker.Clear();
            var closed = await _db.Context.Users.SingleAsync(u => u.Id == user.Id);
            Assert.Equal(UserStatus.Inactive, closed.Status);
            Assert.DoesNotContain("t@test.com", closed.Email);
            Assert.False(_hasher.Verify("1234", closed.PinHash));
            Assert.Null((await _db.Context.TeacherProfiles.SingleAsync()).Bio);
            Assert.Empty(await _db.Context.TeacherDetails.ToListAsync());
            Assert.Empty(_storage.Files);
        }

        [Fact]
        public async Task A_rejection_needs_a_reason_the_holder_can_see()
        {
            var parent = await Seed("p@test.com", UserRole.Student);
            await Request(parent.Id);
            var id = await OnlyRequestId();

            await Assert.ThrowsAsync<DomainValidationException>(() => _service.RejectAsync(id, _admin, "  "));
            await _service.RejectAsync(id, _admin, "Fees are pending");

            Assert.Equal("Fees are pending", (await _service.GetMineAsync(parent.Id))!.AdminNote);
        }
    }
}
