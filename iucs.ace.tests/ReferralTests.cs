using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Xunit;

namespace iucs.ace.tests
{
    public class ReferralTests : IDisposable
    {
        private readonly TestDatabase _db = new();

        public void Dispose() => _db.Dispose();

        [Fact]
        public async Task Code_counts_for_others_but_not_yourself_and_pays_once_after_enrolment()
        {
            var user = await _db.SeedUserAsync("parent@test.com", "x", UserRole.Student);
            var profile = new StudentProfile { UserId = user.Id };
            _db.Context.Add(profile);
            await _db.Context.SaveChangesAsync();
            var service = new ReferralService(_db.UnitOfWork, new AuditLogService(_db.UnitOfWork, _db.CurrentUser));

            var code = (await service.GetMineAsync(user.Id)).Code;
            Assert.Equal(code, (await service.GetMineAsync(user.Id)).Code);
            Assert.Equal(profile.Id, await service.ResolveAsync(code.ToLowerInvariant(), "+91 9000000002", "friend@test.com"));
            Assert.Null(await service.ResolveAsync(code, null, "PARENT@test.com"));
            Assert.Null(await service.ResolveAsync("NOPE", null, null));

            var lead = new Lead { Name = "Friend Family", ReferrerParentProfileId = profile.Id };
            _db.Context.Add(lead);
            await _db.Context.SaveChangesAsync();
            await Assert.ThrowsAsync<DomainValidationException>(() => service.MarkPaidAsync(lead.Id, 500));

            lead.Status = LeadStatus.Enrolled;
            await _db.Context.SaveChangesAsync();
            await service.MarkPaidAsync(lead.Id, 500);
            await Assert.ThrowsAsync<ConflictException>(() => service.MarkPaidAsync(lead.Id, 500));

            var mine = Assert.Single((await service.GetMineAsync(user.Id)).Referrals);
            Assert.Equal(("Friend", "Paid", 500m), (mine.Name, mine.Status, mine.Cashback!.Value));
        }
    }
}
