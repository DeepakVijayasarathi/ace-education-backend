using System.Net;
using System.Reflection;
using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.api.Controllers;
using iucs.ace.api.Services;
using iucs.ace.application.Common;
using iucs.ace.application.Helper;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace iucs.ace.tests
{
    public class SecurityTests
    {
        private static async Task<bool> Allowed(Type controller, string action, UserRole role)
        {
            var attributes = controller.GetCustomAttributes<AuthorizeAttribute>()
                .Concat(controller.GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>())
                .ToList();
            var services = new ServiceCollection().AddLogging().AddAuthorization()
                .AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>()
                .AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>()
                .BuildServiceProvider();
            var policy = await AuthorizationPolicy.CombineAsync(
                services.GetRequiredService<IAuthorizationPolicyProvider>(), attributes);

            // The caller holds every permission: only the role limit can refuse them.
            var claims = new List<Claim> { new(ClaimTypes.Role, role.ToString()) };
            claims.AddRange(Enum.GetValues<PermissionModule>().SelectMany(m => Enum.GetValues<PermissionAction>()
                .Select(a => new Claim(JwtTokenService.PermissionClaimType, $"{m}:{a}"))));
            var user = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            return (await services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, policy!)).Succeeded;
        }

        [Theory]
        [InlineData(typeof(PayoutsController), nameof(PayoutsController.List))]
        [InlineData(typeof(PayoutsController), nameof(PayoutsController.History))]
        [InlineData(typeof(PayoutsController), nameof(PayoutsController.ListApprovals))]
        [InlineData(typeof(PayoutsController), nameof(PayoutsController.ListApprovalRecordings))]
        [InlineData(typeof(PayoutRatesController), nameof(PayoutRatesController.List))]
        [InlineData(typeof(StaffPayoutsController), nameof(StaffPayoutsController.ListEligibleStaff))]
        [InlineData(typeof(StaffPayoutsController), nameof(StaffPayoutsController.Get))]
        [InlineData(typeof(LeaveRequestsController), nameof(LeaveRequestsController.List))]
        [InlineData(typeof(LeaveAllowancesController), nameof(LeaveAllowancesController.List))]
        [InlineData(typeof(LeaveCancellationReportsController), nameof(LeaveCancellationReportsController.Get))]
        public async Task Teachers_and_parents_cannot_read_other_peoples_records(Type controller, string action)
        {
            Assert.False(await Allowed(controller, action, UserRole.Teacher));
            Assert.False(await Allowed(controller, action, UserRole.Student));
            Assert.True(await Allowed(controller, action, UserRole.SubAdmin));
            Assert.True(await Allowed(controller, action, UserRole.Admin));
        }

        [Theory]
        [InlineData(typeof(PayoutsController), nameof(PayoutsController.Mine))]
        [InlineData(typeof(PayoutsController), nameof(PayoutsController.MineSummary))]
        [InlineData(typeof(LeaveRequestsController), nameof(LeaveRequestsController.Mine))]
        [InlineData(typeof(SessionsController), nameof(SessionsController.ListMyRecordings))]
        public async Task Teachers_keep_their_own_records(Type controller, string action) =>
            Assert.True(await Allowed(controller, action, UserRole.Teacher));

        [Fact]
        public async Task Parents_cannot_list_teacher_account_ids() =>
            Assert.False(await Allowed(typeof(UsersController), nameof(UsersController.ListTeachers), UserRole.Student));

        [Fact]
        public void Accountless_tokens_open_only_the_classroom()
        {
            var session = $"/api/sessions/{Guid.NewGuid()}";
            bool Guest(string path, string method = "GET") =>
                SecurityRules.IsAllowedForAccountlessToken("guest-classroom", method, path);

            Assert.True(Guest("/hubs/classroom"));
            Assert.True(Guest("/hubs/classroom/negotiate", "POST"));
            Assert.True(Guest($"{session}/presentation"));
            Assert.True(Guest($"{session}/presentation/file"));
            Assert.False(Guest($"{session}/presentation", "POST"));
            Assert.False(Guest($"{session}/engagement"));
            Assert.False(Guest("/api/gamification/leaderboard"));
            Assert.False(Guest("/api/holidays"));
            Assert.False(Guest("/hubs/monitoring"));
            Assert.False(SecurityRules.IsAllowedForAccountlessToken("recording-observer", "GET", $"{session}/presentation"));
        }

        [Fact]
        public async Task Leaderboard_needs_a_class_unless_admin()
        {
            var controller = new GamificationController(null!)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Student")], "test")),
                    },
                },
            };

            Assert.IsType<ForbidResult>((await controller.Leaderboard(null)).Result);
        }

        [Fact]
        public void A_room_invite_key_fits_one_owner_and_room()
        {
            var owner = Guid.NewGuid();
            var key = SecurityRules.PersonalRoomKey("signing-secret", owner, "room-a");

            Assert.True(SecurityRules.IsPersonalRoomKey(key, "signing-secret", owner, "room-a"));
            Assert.False(SecurityRules.IsPersonalRoomKey(null, "signing-secret", owner, "room-a"));
            Assert.False(SecurityRules.IsPersonalRoomKey(key, "signing-secret", Guid.NewGuid(), "room-a"));
            Assert.False(SecurityRules.IsPersonalRoomKey(key, "signing-secret", owner, "room-b"));
        }

        [Theory]
        [InlineData("203.0.113.9", null, "203.0.113.9")] // internet caller: header ignored
        [InlineData("172.18.0.1", null, "1.2.3.4")] // proxy on the Docker network
        [InlineData("172.18.0.1", "10.0.0.5", "172.18.0.1")] // only the configured proxy
        [InlineData("10.0.0.5", "10.0.0.5", "1.2.3.4")]
        public async Task Forwarded_for_is_believed_only_from_trusted_proxies(string caller, string? knownProxy, string expected)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ForwardedHeaders:KnownProxies:0"] = knownProxy }
                    .Where(p => p.Value is not null))
                .Build();
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse(caller);
            context.Request.Headers["X-Forwarded-For"] = "1.2.3.4";

            await new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance,
                Options.Create(SecurityRules.TrustedProxyOptions(configuration))).Invoke(context);

            Assert.Equal(expected, context.Connection.RemoteIpAddress!.ToString());
        }

        [Fact]
        public async Task Changing_the_pin_changes_the_session_stamp_carried_by_tokens()
        {
            using var db = new TestDatabase();
            var hasher = new BcryptPasswordHasher();
            var user = await db.SeedUserAsync("t@test.com", hasher.Hash("1234"), UserRole.Teacher);
            var tokens = new JwtTokenService(Options.Create(new JwtOptions
            {
                Issuer = "i", Audience = "a", SigningKey = new string('k', 32), AccessTokenMinutes = 5,
            }));
            var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler()
                .ReadJwtToken(tokens.CreateToken(user, []).AccessToken);
            var issued = token.Claims.Single(c => c.Type == SessionStamp.ClaimType).Value;

            Assert.Equal(SessionStamp.For(user.PinHash), issued);
            Assert.NotEqual(SessionStamp.For(hasher.Hash("5678")), issued);
        }

        [Fact]
        public async Task Local_storage_delete_removes_the_file()
        {
            var root = Directory.CreateTempSubdirectory().FullName;
            try
            {
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:LocalPath"] = root })
                    .Build();
                var storage = new LocalFileStorage(new Env(root), configuration, new HttpContextAccessor(), null);
                var stored = await storage.StoreAsync(new MemoryStream([1]), "a.pdf");

                await storage.DeleteAsync(stored.RelativePath);
                await storage.DeleteAsync(stored.RelativePath); // already gone: no error

                Assert.Null(await storage.OpenReadAsync(stored.RelativePath));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private sealed class Env(string root) : IWebHostEnvironment
        {
            public string WebRootPath { get; set; } = root;
            public IFileProvider WebRootFileProvider { get; set; } = null!;
            public string ApplicationName { get; set; } = "t";
            public IFileProvider ContentRootFileProvider { get; set; } = null!;
            public string ContentRootPath { get; set; } = root;
            public string EnvironmentName { get; set; } = "Development";
        }
    }
}
