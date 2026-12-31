using System.Reflection;
using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.api.Controllers;
using iucs.ace.api.Services;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Helper;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Communication;
using iucs.ace.domain.Entities.Integrations;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace iucs.ace.tests
{
    /// <summary>Who may act on whose account, and how far a Sub Admin can hand out permissions.</summary>
    public class AccessControlTests : IDisposable
    {
        private const string Users = nameof(PermissionModule.UserManagement);
        private const string Settings = nameof(PermissionModule.Settings);
        private const string Billing = nameof(PermissionModule.BillingFinance);

        private readonly TestDatabase _db = new();
        private readonly BcryptPasswordHasher _hasher = new();
        private readonly FakeEmailSender _emailSender = new();
        private readonly FakeBulkFileReader _bulkFile = new();
        private readonly AuditLogService _auditLog;
        private readonly NotificationService _notifications;
        private readonly UserService _users;
        private readonly RoleService _roles;
        private readonly AccessRequestService _access;

        public AccessControlTests()
        {
            _auditLog = new AuditLogService(_db.UnitOfWork, _db.CurrentUser);
            var templates = new EmailTemplateService(_db.UnitOfWork, _auditLog, new MemoryCache(new MemoryCacheOptions()));
            _notifications = new NotificationService(_db.UnitOfWork, _emailSender, templates, NullLogger<NotificationService>.Instance);
            _users = new UserService(
                _db.UnitOfWork, _hasher, _notifications, templates, _auditLog, _emailSender,
                new FakeWhatsAppSender(), new FakeSmsSender(), _bulkFile,
                new AesGcmPinVault(Options.Create(new PinVaultOptions { Key = "test-key-test-key-test-key-test-key" })),
                NullLogger<UserService>.Instance);
            _roles = new RoleService(_db.UnitOfWork, _auditLog);
            _access = new AccessRequestService(_db.UnitOfWork, _auditLog, _notifications);
        }

        public void Dispose() => _db.Dispose();

        private static PermissionDto Full(string module) =>
            new() { Module = module, CanView = true, CanCreate = true, CanEdit = true, CanDelete = true, CanApprove = true };

        private Task<User> SeedAsync(UserRole role) => _db.SeedUserAsync($"{Guid.NewGuid():N}@test.com", "old-hash", role);

        private async Task<User> SeedSubAdminAsync(params string[] modules)
        {
            var user = await SeedAsync(UserRole.SubAdmin);
            _db.Context.SubAdminPermissions.AddRange(modules.Select(m => new SubAdminPermission
            {
                UserId = user.Id, Module = m, CanView = true, CanCreate = true, CanEdit = true, CanDelete = true, CanApprove = true,
            }));
            await _db.Context.SaveChangesAsync();
            return user;
        }

        private async Task<User> SeedParentAsync(string? phone)
        {
            var user = await SeedAsync(UserRole.Student);
            user.Phone = phone;
            _db.Context.StudentProfiles.Add(new StudentProfile { UserId = user.Id, GuardianEmail = $"guardian-{user.Id:N}@test.com" });
            await _db.Context.SaveChangesAsync();
            return user;
        }

        private async Task<RoleDefinition> SeedRoleAsync(string name, params string[] modules)
        {
            var role = new RoleDefinition
            {
                Name = name, DisplayName = name,
                Permissions = modules.Select(m => new RolePermission
                {
                    Module = m, CanView = true, CanCreate = true, CanEdit = true, CanDelete = true, CanApprove = true,
                }).ToList(),
            };
            _db.Context.RoleDefinitions.Add(role);
            await _db.Context.SaveChangesAsync();
            return role;
        }

        private async Task EnableEmailAsync()
        {
            _db.Context.Integrations.Add(new Integration { Key = "email", Name = "Email", IsEnabled = true });
            await _db.Context.SaveChangesAsync();
        }

        private Task<User> ReloadAsync(User user) => _db.Context.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);

        private Task<List<string>> ModulesOfAsync(Guid userId) =>
            _db.Context.SubAdminPermissions.AsNoTracking().Where(p => p.UserId == userId).Select(p => p.Module).ToListAsync();

        private static UpdateUserRequest Edit(User user, string? email = null, string? phone = null, string firstName = "Test") =>
            new() { FirstName = firstName, LastName = user.LastName, Email = email ?? user.Email, Phone = phone ?? user.Phone };

        private static T SignedInAs<T>(T controller, Guid userId) where T : ControllerBase
        {
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test")),
                },
            };
            return controller;
        }

        private UsersController UsersApi(User caller) => SignedInAs(new UsersController(_users, _roles, null!), caller.Id);

        /// <summary>The caller holds every permission: only a role limit can refuse them.</summary>
        private static async Task<bool> AllowedAsync(Type controller, string action, UserRole role)
        {
            var services = new ServiceCollection().AddLogging().AddAuthorization()
                .AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>()
                .AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>()
                .BuildServiceProvider();
            var policy = await AuthorizationPolicy.CombineAsync(
                services.GetRequiredService<IAuthorizationPolicyProvider>(),
                controller.GetCustomAttributes<AuthorizeAttribute>()
                    .Concat(controller.GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>()));
            var claims = new List<Claim> { new(ClaimTypes.Role, role.ToString()) };
            claims.AddRange(Enum.GetValues<PermissionModule>().SelectMany(m => Enum.GetValues<PermissionAction>()
                .Select(a => new Claim(JwtTokenService.PermissionClaimType, $"{m}:{a}"))));
            return (await services.GetRequiredService<IAuthorizationService>()
                .AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), policy!)).Succeeded;
        }

        // ---- 1. Email history ----

        [Theory]
        [InlineData(nameof(CommunicationsController.BulkEmailRecipients))]
        [InlineData(nameof(CommunicationsController.BulkEmailHistory))]
        [InlineData(nameof(CommunicationsController.BulkEmailHistoryDetail))]
        [InlineData(nameof(CommunicationsController.EmailHistory))]
        public async Task Only_office_staff_read_email_history(string action)
        {
            Assert.False(await AllowedAsync(typeof(CommunicationsController), action, UserRole.Student));
            Assert.False(await AllowedAsync(typeof(CommunicationsController), action, UserRole.Teacher));
            Assert.True(await AllowedAsync(typeof(CommunicationsController), action, UserRole.Admin));
            Assert.True(await AllowedAsync(typeof(CommunicationsController), action, UserRole.SubAdmin));
            Assert.True(await AllowedAsync(typeof(CommunicationsController), action, UserRole.AdmissionTeam));
        }

        [Fact]
        public async Task Parents_can_still_reply_to_a_bulk_email()
        {
            Assert.True(await AllowedAsync(
                typeof(CommunicationsController), nameof(CommunicationsController.ReplyToBulkEmail), UserRole.Student));
        }

        [Fact]
        public async Task Email_history_size_is_clamped()
        {
            var parent = await SeedParentAsync(null);
            _db.Context.Notifications.AddRange(Enumerable.Range(0, 510).Select(i => new Notification
            {
                RecipientUserId = parent.Id, Type = NotificationType.General, Channel = NotificationChannel.Email,
                Subject = $"s{i}", Body = "b", Status = NotificationStatus.Sent,
            }));
            await _db.Context.SaveChangesAsync();
            var reports = new ReportsService(_db.UnitOfWork, _notifications);

            Assert.Equal(500, (await reports.GetEmailHistoryAsync(null, int.MaxValue)).Count);
            Assert.Single(await reports.GetEmailHistoryAsync(null, -5));
            Assert.Equal(20, (await reports.GetEmailHistoryAsync(null, 20)).Count);
        }

        // ---- 2. Acting on a more powerful account ----

        [Fact]
        public async Task Sub_admin_cannot_change_an_admin_account()
        {
            await EnableEmailAsync();
            var caller = await SeedSubAdminAsync(Users);
            var admin = await SeedAsync(UserRole.Admin);

            await Assert.ThrowsAsync<ForbiddenException>(() => UsersApi(caller).Update(admin.Id, Edit(admin, email: "mine@test.com"), default));
            await Assert.ThrowsAsync<ForbiddenException>(() => UsersApi(caller).Update(admin.Id, Edit(admin, firstName: "Renamed"), default));
            await Assert.ThrowsAsync<ForbiddenException>(() => UsersApi(caller).ResendCredentials(
                admin.Id, new ResendCredentialsRequest { Channel = CredentialChannel.Email }, default));

            var after = await ReloadAsync(admin);
            Assert.Equal((admin.Email, "Test", "old-hash"), (after.Email, after.FirstName, after.PinHash));
            Assert.Empty(_emailSender.Sent);
        }

        [Fact]
        public async Task Admin_can_change_another_admin_and_resend_their_credentials()
        {
            await EnableEmailAsync();
            var caller = await SeedAsync(UserRole.Admin);
            var other = await SeedAsync(UserRole.Admin);

            await UsersApi(caller).Update(other.Id, Edit(other, email: "new-admin@test.com"), default);
            await UsersApi(caller).ResendCredentials(other.Id, new ResendCredentialsRequest { Channel = CredentialChannel.Email }, default);

            var after = await ReloadAsync(other);
            Assert.Equal("new-admin@test.com", after.Email);
            Assert.NotEqual("old-hash", after.PinHash);
        }

        [Fact]
        public async Task Sub_admin_cannot_take_over_a_peer_who_holds_more()
        {
            await EnableEmailAsync();
            var caller = await SeedSubAdminAsync(Users);
            var peer = await SeedSubAdminAsync(Users, Billing);
            var api = UsersApi(caller);

            await Assert.ThrowsAsync<ForbiddenException>(() => api.Update(peer.Id, Edit(peer, email: "mine@test.com"), default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.Update(peer.Id, Edit(peer, phone: "9876543210"), default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.ResendCredentials(
                peer.Id, new ResendCredentialsRequest { Channel = CredentialChannel.Email }, default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.ResetPin(peer.Id, default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.SetStatus(
                peer.Id, new UpdateUserStatusRequest { Status = UserStatus.Suspended }, default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.ChangeRole(
                peer.Id, new ChangeUserRoleRequest { Role = UserRole.Teacher }, default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.Delete(peer.Id, default));

            var after = await ReloadAsync(peer);
            Assert.Equal((peer.Email, null, "old-hash", UserStatus.Active, UserRole.SubAdmin),
                (after.Email, after.Phone, after.PinHash, after.Status, after.Role));
            Assert.Empty(_emailSender.Sent);

            // Correcting that peer's name hands nobody access, so it still works.
            await api.Update(peer.Id, Edit(peer, firstName: "Asha"), default);
            Assert.Equal("Asha", (await ReloadAsync(peer)).FirstName);
        }

        [Fact]
        public async Task Sub_admin_can_still_manage_an_equal_peer_and_a_parent()
        {
            await EnableEmailAsync();
            var caller = await SeedSubAdminAsync(Users, Billing);
            var api = UsersApi(caller);
            foreach (var target in new[] { await SeedSubAdminAsync(Users), await SeedParentAsync(null) })
            {
                await api.Update(target.Id, Edit(target, email: $"new-{target.Id:N}@test.com", phone: "9876543210"), default);
                await api.ResendCredentials(target.Id, new ResendCredentialsRequest { Channel = CredentialChannel.Email }, default);
                await api.ResetPin(target.Id, default);
                await api.SetStatus(target.Id, new UpdateUserStatusRequest { Status = UserStatus.Suspended }, default);
                Assert.Equal(($"new-{target.Id:N}@test.com", UserStatus.Suspended),
                    ((await ReloadAsync(target)).Email, (await ReloadAsync(target)).Status));
                _db.Context.ChangeTracker.Clear(); // a real request starts with a fresh context
                await api.ChangeRole(target.Id, new ChangeUserRoleRequest { Role = UserRole.Teacher }, default);
                Assert.Equal(UserRole.Teacher, (await ReloadAsync(target)).Role);
                _db.Context.ChangeTracker.Clear();
                await api.Delete(target.Id, default);
                Assert.False(await _db.Context.Users.AnyAsync(u => u.Id == target.Id));
            }
        }

        // ---- 3. Granting past your own permissions ----

        [Fact]
        public async Task Sub_admin_can_only_create_accounts_on_presets_within_their_own_grants()
        {
            var caller = await SeedSubAdminAsync(Users);
            var founder = await SeedRoleAsync("admin-management", Users, Billing);
            var helper = await SeedRoleAsync("helper", Users);
            CreateUserRequest On(RoleDefinition role, string email) =>
                new() { Email = email, FirstName = "New", Role = UserRole.SubAdmin, RoleDefinitionId = role.Id };

            await Assert.ThrowsAsync<ForbiddenException>(() => UsersApi(caller).Create(On(founder, "a@test.com"), default));
            Assert.False(await _db.Context.Users.AnyAsync(u => u.Email == "a@test.com"));

            await UsersApi(caller).Create(On(helper, "b@test.com"), default);
            var created = await _db.Context.Users.SingleAsync(u => u.Email == "b@test.com");
            Assert.Equal([Users], await ModulesOfAsync(created.Id));

            await UsersApi(await SeedAsync(UserRole.Admin)).Create(On(founder, "c@test.com"), default);
            Assert.True(await _db.Context.Users.AnyAsync(u => u.Email == "c@test.com"));
        }

        [Fact]
        public async Task Sub_admin_cannot_edit_the_role_assigned_to_themselves()
        {
            var role = await SeedRoleAsync("it-admin", Settings);
            var caller = await SeedSubAdminAsync(Settings);
            caller.RoleDefinitionId = role.Id;
            await _db.Context.SaveChangesAsync();
            var api = SignedInAs(new RolesController(_roles), caller.Id);
            SaveRoleRequest With(params string[] modules) =>
                new() { Name = "it-admin", DisplayName = "IT", Permissions = modules.Select(Full).ToList() };

            await Assert.ThrowsAsync<ForbiddenException>(() => api.Update(role.Id, With(Settings, Billing), default));
            // Not even with grants they already hold.
            await Assert.ThrowsAsync<ForbiddenException>(() => api.Update(role.Id, With(Settings), default));
            Assert.Equal([Settings], await ModulesOfAsync(caller.Id));

            _db.Context.ChangeTracker.Clear();
            await SignedInAs(new RolesController(_roles), (await SeedAsync(UserRole.Admin)).Id)
                .Update(role.Id, With(Settings, Billing), default);
            Assert.Equal([Billing, Settings], (await ModulesOfAsync(caller.Id)).Order());
        }

        [Fact]
        public async Task Sub_admin_cannot_put_permissions_they_lack_into_a_role()
        {
            var caller = await SeedSubAdminAsync(Settings, Users);
            var role = await SeedRoleAsync("helper", Users);
            var api = SignedInAs(new RolesController(_roles), caller.Id);
            SaveRoleRequest Role(string name, params string[] modules) =>
                new() { Name = name, DisplayName = name, Permissions = modules.Select(Full).ToList() };

            await Assert.ThrowsAsync<ForbiddenException>(() => api.Create(Role("sneaky", Billing), default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.Update(role.Id, Role("helper", Users, Billing), default));
            Assert.False(await _db.Context.RoleDefinitions.AnyAsync(r => r.Name == "sneaky"));
            Assert.Equal([Users], await _db.Context.RolePermissions.AsNoTracking()
                .Where(p => p.RoleDefinitionId == role.Id).Select(p => p.Module).ToListAsync());

            _db.Context.ChangeTracker.Clear();
            await api.Create(Role("fine", Users), default);
            await api.Update(role.Id, Role("helper", Settings), default);
            Assert.Equal([Settings], await _db.Context.RolePermissions.AsNoTracking()
                .Where(p => p.RoleDefinitionId == role.Id).Select(p => p.Module).ToListAsync());

            await SignedInAs(new RolesController(_roles), (await SeedAsync(UserRole.Admin)).Id).Create(Role("billing", Billing), default);
            Assert.True(await _db.Context.RoleDefinitions.AnyAsync(r => r.Name == "billing"));
        }

        [Fact]
        public async Task Refusals_name_the_module_as_the_permissions_screen_does()
        {
            (await _db.Context.PermissionModuleDefinitions.SingleAsync(m => m.Key == Billing)).Label = "Billing & Finance";
            _db.Context.Remove(await _db.Context.PermissionModuleDefinitions.SingleAsync(m => m.Key == Settings));
            await _db.Context.SaveChangesAsync();
            var caller = await SeedSubAdminAsync(Users);
            var labelled = await SeedSubAdminAsync(Billing);
            var unlabelled = await SeedSubAdminAsync(Settings);
            async Task<string> Refusal(Func<Task> act) => (await Assert.ThrowsAsync<ForbiddenException>(act)).Message;

            Assert.Equal("This account holds 'Billing & Finance' permissions you don't have, so only an Admin can change it.",
                await Refusal(() => UsersApi(caller).ResetPin(labelled.Id, default)));
            Assert.Equal("You can't grant 'Billing & Finance' permissions you don't hold yourself.",
                await Refusal(() => _users.SetPermissionsAsync(unlabelled.Id, caller.Id, [Full(Billing)])));

            // A module missing from the list falls back to its key.
            Assert.Contains("'Settings'", await Refusal(() => UsersApi(caller).ResetPin(unlabelled.Id, default)));
            Assert.Contains("'Settings'", await Refusal(() => _users.SetPermissionsAsync(labelled.Id, caller.Id, [Full(Settings)])));
        }

        [Fact]
        public async Task Partial_grants_count_action_by_action()
        {
            var caller = await SeedAsync(UserRole.SubAdmin);
            _db.Context.SubAdminPermissions.Add(new SubAdminPermission { UserId = caller.Id, Module = Billing, CanView = true });
            await _db.Context.SaveChangesAsync();
            var peer = await SeedAsync(UserRole.SubAdmin);

            await Assert.ThrowsAsync<ForbiddenException>(() => _users.SetPermissionsAsync(
                peer.Id, caller.Id, [new PermissionDto { Module = Billing, CanView = true, CanApprove = true }]));
            await _users.SetPermissionsAsync(peer.Id, caller.Id, [new PermissionDto { Module = Billing, CanView = true }]);
            Assert.Equal([Billing], await ModulesOfAsync(peer.Id));
        }

        [Fact]
        public async Task Access_requests_cannot_be_self_reviewed_or_approved_past_the_reviewers_grants()
        {
            var requester = await SeedSubAdminAsync(Users);
            var weakReviewer = await SeedSubAdminAsync(Users);
            var strongReviewer = await SeedSubAdminAsync(Users, Billing);
            var submitted = await _access.SubmitAsync(requester.Id, new SubmitAccessRequestRequest { RequestedModules = [Billing] });
            Task Review(User by, bool approve) => SignedInAs(new AccessRequestsController(_access), by.Id)
                .Review(submitted.Id, new ReviewAccessRequestRequest { Approve = approve }, default);

            await Assert.ThrowsAsync<ForbiddenException>(() => Review(requester, true));
            await Assert.ThrowsAsync<ForbiddenException>(() => Review(weakReviewer, true));
            await _db.Context.SaveChangesAsync(); // a refusal must leave nothing half-changed behind
            Assert.Equal(AccessRequestStatus.Pending,
                (await _db.Context.AccessRequests.AsNoTracking().SingleAsync(r => r.Id == submitted.Id)).Status);
            Assert.Equal([Users], await ModulesOfAsync(requester.Id));

            await Review(strongReviewer, true);
            Assert.Equal([Billing, Users], (await ModulesOfAsync(requester.Id)).Order());
        }

        [Fact]
        public async Task A_reviewer_can_reject_a_request_for_modules_they_lack()
        {
            var requester = await SeedSubAdminAsync();
            var reviewer = await SeedSubAdminAsync(Users);
            var submitted = await _access.SubmitAsync(requester.Id, new SubmitAccessRequestRequest { RequestedModules = [Billing] });

            var reviewed = await _access.ReviewAsync(submitted.Id, reviewer.Id, new ReviewAccessRequestRequest { Approve = false });

            Assert.Equal(AccessRequestStatus.Rejected, reviewed.Status);
            Assert.Empty(await ModulesOfAsync(requester.Id));
        }

        // ---- 4. CSV export ----

        [Fact]
        public async Task Csv_export_is_not_cut_at_the_screens_page_size()
        {
            _db.Context.Users.AddRange(Enumerable.Range(0, 130).Select(i => new User
            {
                Email = $"bulk{i}@test.com", PinHash = "x", FirstName = "Bulk", LastName = $"{i}", Role = UserRole.Student,
            }));
            await _db.Context.SaveChangesAsync();

            var csv = await _users.ExportCsvAsync(UserRole.Student);
            Assert.Equal(130, csv.Split('\n').Count(line => line.Contains("@test.com")));

            // The screen keeps its own cap.
            Assert.Equal(100, (await _users.ListAsync(UserRole.Student, null, 1, 5000)).Items.Count);
        }

        // ---- 5. Own profile phone ----

        [Fact]
        public async Task Parent_cannot_take_a_phone_another_parent_signs_in_with()
        {
            await SeedParentAsync("+91 98765 43210");
            var parent = await SeedParentAsync("9000000001");

            await Assert.ThrowsAsync<ConflictException>(() => UsersApi(parent).UpdateMe(Edit(parent, phone: "098765-43210"), default));
            Assert.Equal("9000000001", (await ReloadAsync(parent)).Phone);

            await UsersApi(parent).UpdateMe(Edit(parent, phone: "9000000002"), default);
            Assert.Equal("9000000002", (await ReloadAsync(parent)).Phone);
        }

        [Fact]
        public async Task Shared_phones_that_never_affect_login_are_still_accepted()
        {
            // Two parents already sharing a number: the rest of the profile must stay editable.
            await SeedParentAsync("9876543210");
            var sharing = await SeedParentAsync("+91 9876543210");
            await UsersApi(sharing).UpdateMe(Edit(sharing, phone: "9876543210", firstName: "Asha"), default);
            Assert.Equal("Asha", (await ReloadAsync(sharing)).FirstName);

            // Phone login only looks at parents, so a teacher may have a parent's number.
            var teacher = await SeedAsync(UserRole.Teacher);
            await UsersApi(teacher).UpdateMe(Edit(teacher, phone: "9876543210"), default);
            Assert.Equal("9876543210", (await ReloadAsync(teacher)).Phone);
        }

        [Fact]
        public async Task Staff_cannot_give_a_parent_a_phone_another_parent_signs_in_with()
        {
            var taken = await SeedParentAsync("+91 98765 43210");
            var parent = await SeedParentAsync("9000000001");
            var teacher = await SeedAsync(UserRole.Teacher);
            teacher.Phone = "9876543210";
            await _db.Context.SaveChangesAsync();
            var api = UsersApi(await SeedAsync(UserRole.Admin));
            CreateUserRequest New(string email, UserRole role, string phone) =>
                new() { Email = email, FirstName = "New", Role = role, Phone = phone };

            await Assert.ThrowsAsync<ConflictException>(() => api.Update(parent.Id, Edit(parent, phone: "098765-43210"), default));
            await Assert.ThrowsAsync<ConflictException>(() => api.Create(New("a@test.com", UserRole.Student, "9876543210"), default));
            await Assert.ThrowsAsync<ConflictException>(() => api.ChangeRole(
                teacher.Id, new ChangeUserRoleRequest { Role = UserRole.Student }, default));
            await _db.Context.SaveChangesAsync(); // a refusal must leave nothing half-changed behind
            Assert.Equal("9000000001", (await ReloadAsync(parent)).Phone);
            Assert.Equal(UserRole.Teacher, (await ReloadAsync(teacher)).Role);
            Assert.False(await _db.Context.Users.AnyAsync(u => u.Email == "a@test.com"));

            // Free numbers, an unchanged number and a non-parent all still go through.
            await api.Update(taken.Id, Edit(taken, firstName: "Asha"), default);
            await api.Update(parent.Id, Edit(parent, phone: "9000000002"), default);
            await api.Create(New("b@test.com", UserRole.Student, "9000000003"), default);
            await api.Create(New("c@test.com", UserRole.Teacher, "9876543210"), default);
            Assert.Equal("9000000002", (await ReloadAsync(parent)).Phone);
            Assert.Equal(2, await _db.Context.Users.CountAsync(u => u.Email == "b@test.com" || u.Email == "c@test.com"));
        }

        [Fact]
        public async Task Bulk_import_reports_a_taken_parent_phone_on_its_row_and_carries_on()
        {
            await SeedParentAsync("9876543210");
            Dictionary<string, string> Row(string email, string phone) =>
                new() { ["Email"] = email, ["FirstName"] = "Bulk", ["Phone"] = phone };
            _bulkFile.Rows =
                [Row("a@test.com", "+91 9876543210"), Row("b@test.com", "9000000001"), Row("c@test.com", "9000000001"), Row("d@test.com", "")];

            var result = await _users.BulkImportAsync(Stream.Null, "parents.csv", UserRole.Student);

            Assert.Equal((4, 2, 2), (result.TotalRows, result.SucceededCount, result.FailedCount));
            Assert.Equal([2, 4], result.Errors.Select(e => e.RowNumber));
            Assert.All(result.Errors, e => Assert.Contains("already used by another parent", e.Message));
            Assert.Equal(["b@test.com", "d@test.com"], await _db.Context.Users.AsNoTracking()
                .Where(u => u.FirstName == "Bulk").Select(u => u.Email).OrderBy(e => e).ToListAsync());
        }

        [Fact]
        public async Task The_system_can_still_create_a_parent_whose_phone_is_taken()
        {
            // Enrolment and demo booking: a family that is paying must not be stopped here.
            await SeedParentAsync("9876543210");
            await _users.CreateAsync(new CreateUserRequest
            {
                Email = "enrolling@test.com", FirstName = "New", Role = UserRole.Student, Phone = "9876543210",
            });
            Assert.True(await _db.Context.Users.AnyAsync(u => u.Email == "enrolling@test.com"));
        }

        [Fact]
        public async Task Own_profile_ignores_email_and_department()
        {
            // Demos are matched to a parent by email, so choosing your own would open another family's.
            var parent = await SeedParentAsync(null);
            await UsersApi(parent).UpdateMe(Edit(parent, email: "other-family@test.com", firstName: "Asha"), default);
            var after = await ReloadAsync(parent);
            Assert.Equal((parent.Email, "Asha"), (after.Email, after.FirstName));

            var teacher = await SeedAsync(UserRole.Teacher);
            _db.Context.TeacherProfiles.Add(new TeacherProfile { UserId = teacher.Id });
            await _db.Context.SaveChangesAsync();
            var request = Edit(teacher);
            request.DepartmentId = Guid.NewGuid();
            await UsersApi(teacher).UpdateMe(request, default);
            Assert.Null((await _db.Context.TeacherProfiles.AsNoTracking().SingleAsync(t => t.UserId == teacher.Id)).DepartmentId);
        }

        // ---- 6. Admission Team accounts ----

        [Fact]
        public async Task Sub_admin_cannot_create_become_or_take_over_an_admission_team_account_that_holds_more()
        {
            await EnableEmailAsync();
            await SeedRoleAsync("admission", Users, Billing);
            var caller = await SeedSubAdminAsync(Users);
            var member = await SeedAsync(UserRole.AdmissionTeam);
            var teacher = await SeedAsync(UserRole.Teacher);
            var api = UsersApi(caller);

            await Assert.ThrowsAsync<ForbiddenException>(() => api.Create(
                new CreateUserRequest { Email = "a@test.com", FirstName = "New", Role = UserRole.AdmissionTeam }, default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.ChangeRole(
                teacher.Id, new ChangeUserRoleRequest { Role = UserRole.AdmissionTeam }, default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.ResetPin(member.Id, default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.ResendCredentials(
                member.Id, new ResendCredentialsRequest { Channel = CredentialChannel.Email }, default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.Update(member.Id, Edit(member, email: "mine@test.com"), default));
            await Assert.ThrowsAsync<ForbiddenException>(() => api.Update(member.Id, Edit(member, phone: "9876543210"), default));

            await _db.Context.SaveChangesAsync(); // a refusal must leave nothing half-changed behind
            Assert.False(await _db.Context.Users.AnyAsync(u => u.Email == "a@test.com"));
            Assert.Equal(UserRole.Teacher, (await ReloadAsync(teacher)).Role);
            var after = await ReloadAsync(member);
            Assert.Equal((member.Email, null, "old-hash"), (after.Email, after.Phone, after.PinHash));
            Assert.Empty(_emailSender.Sent);

            await api.Update(member.Id, Edit(member, firstName: "Asha"), default);
            Assert.Equal("Asha", (await ReloadAsync(member)).FirstName);
        }

        [Theory]
        [InlineData(UserRole.Admin)]
        [InlineData(UserRole.SubAdmin)]
        public async Task Callers_holding_the_admission_grants_can_manage_the_admission_team(UserRole callerRole)
        {
            await EnableEmailAsync();
            await SeedRoleAsync("admission", Users, Billing);
            var caller = callerRole == UserRole.Admin ? await SeedAsync(callerRole) : await SeedSubAdminAsync(Users, Billing);
            var teacher = await SeedAsync(UserRole.Teacher);
            var api = UsersApi(caller);

            await api.Create(new CreateUserRequest { Email = "a@test.com", FirstName = "New", Role = UserRole.AdmissionTeam }, default);
            _db.Context.ChangeTracker.Clear();
            await api.ChangeRole(teacher.Id, new ChangeUserRoleRequest { Role = UserRole.AdmissionTeam }, default);
            _db.Context.ChangeTracker.Clear();
            await api.Update(teacher.Id, Edit(teacher, email: "moved@test.com"), default);
            await api.ResetPin(teacher.Id, default);
            await api.ResendCredentials(teacher.Id, new ResendCredentialsRequest { Channel = CredentialChannel.Email }, default);

            var after = await ReloadAsync(teacher);
            Assert.Equal(("moved@test.com", UserRole.AdmissionTeam), (after.Email, after.Role));
            Assert.NotEqual("old-hash", after.PinHash);
        }

        [Fact]
        public async Task Sub_admin_can_manage_parents_and_teachers_whose_presets_hold_more()
        {
            await SeedRoleAsync("parent", Billing);
            await SeedRoleAsync("teacher", Billing);
            var api = UsersApi(await SeedSubAdminAsync(Users));
            foreach (var role in new[] { UserRole.Student, UserRole.Teacher })
            {
                await api.Create(new CreateUserRequest { Email = $"{role}@test.com", FirstName = "New", Role = role }, default);
                var created = await _db.Context.Users.AsNoTracking().SingleAsync(u => u.Email == $"{role}@test.com".ToLower());
                await api.Update(created.Id, Edit(created, email: $"new-{role}@test.com"), default);
                await api.ResetPin(created.Id, default);
            }
        }

        // ---- 7. PIN vault key ----

        [Fact]
        public void Missing_pin_vault_key_is_warned_about_outside_development()
        {
            Assert.Contains("PinVault:Key is not set", SecurityRules.PinVaultWarning(null, isDevelopment: false));
            Assert.NotNull(SecurityRules.PinVaultWarning(" ", isDevelopment: false));
            Assert.Null(SecurityRules.PinVaultWarning(null, isDevelopment: true));
            Assert.Null(SecurityRules.PinVaultWarning("a-key", isDevelopment: false));
        }

        // ---- 8. Reveal PIN ----

        [Fact]
        public async Task Only_an_admin_can_reveal_a_pin()
        {
            Assert.True(await AllowedAsync(typeof(UsersController), nameof(UsersController.RevealPin), UserRole.Admin));
            foreach (var role in Enum.GetValues<UserRole>().Where(r => r != UserRole.Admin))
            {
                Assert.False(await AllowedAsync(typeof(UsersController), nameof(UsersController.RevealPin), role));
            }
        }
    }
}
