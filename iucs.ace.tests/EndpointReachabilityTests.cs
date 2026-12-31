using System.Reflection;
using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.api.Controllers;
using iucs.ace.api.Data;
using iucs.ace.application.Common;
using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace iucs.ace.tests
{
    /// <summary>
    /// Fails when a controller action becomes reachable by a parent, a teacher or the public without
    /// anyone having reviewed it. Uses the presets in code: grants an Admin adds to the parent or
    /// teacher role on the Roles screen are not seen here, nor are SignalR hubs or minimal APIs.
    /// </summary>
    public class EndpointReachabilityTests
    {
        private static readonly ServiceProvider Services = new ServiceCollection().AddLogging().AddAuthorization()
            .AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>()
            .AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>()
            .BuildServiceProvider();

        private static List<ControllerActionDescriptor> Actions()
        {
            var services = new ServiceCollection().AddLogging();
            services.AddControllers().AddApplicationPart(typeof(UsersController).Assembly);
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<IActionDescriptorCollectionProvider>()
                .ActionDescriptors.Items.OfType<ControllerActionDescriptor>()
                .Where(a => a.ControllerTypeInfo.Assembly == typeof(UsersController).Assembly).ToList();
        }

        /// <summary>Sign-in finds a role's permissions by name; a renamed seed would leave everyone in it with none.</summary>
        [Theory]
        [InlineData(UserRole.Student)]
        [InlineData(UserRole.Teacher)]
        [InlineData(UserRole.AdmissionTeam)]
        public void EveryRoleNameSignInLooksUp_IsSeeded_WithPermissions(UserRole role)
        {
            var name = (string?)typeof(iucs.ace.application.Services.AuthService)
                .GetMethod("SystemRoleNameFor", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [role]);
            var seeds = (IEnumerable<(string Name, string DisplayName, string Description, string DefaultRoute, PermissionDto[] Permissions)>)
                typeof(DatabaseInitializer).GetMethod("SystemRoleSeeds", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
            Assert.NotEmpty(Assert.Single(seeds, s => s.Name == name).Permissions);
        }

        private static ClaimsPrincipal SignedIn(UserRole role, string preset)
        {
            var seeds = (IEnumerable<(string Name, string DisplayName, string Description, string DefaultRoute, PermissionDto[] Permissions)>)
                typeof(DatabaseInitializer).GetMethod("SystemRoleSeeds", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
            var grants = seeds.Single(s => s.Name == preset).Permissions
                .Select(p => (p.Module, p.CanView, p.CanCreate, p.CanEdit, p.CanDelete, p.CanApprove))
                .Concat(RequiredSystemRolePermissions.All.Where(g => g.RoleName == preset)
                    .Select(g => (g.Module.ToString(), g.View, g.Create, g.Edit, g.Delete, g.Approve)));
            var claims = new List<Claim> { new(ClaimTypes.Role, role.ToString()) };
            void Add(bool on, string module, PermissionAction action)
            {
                if (on) claims.Add(new Claim(JwtTokenService.PermissionClaimType, $"{module}:{action}"));
            }
            foreach (var (module, view, create, edit, delete, approve) in grants)
            {
                Add(view, module, PermissionAction.View);
                Add(create, module, PermissionAction.Create);
                Add(edit, module, PermissionAction.Edit);
                Add(delete, module, PermissionAction.Delete);
                Add(approve, module, PermissionAction.Approve);
            }
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        }

        /// <summary>What a parent (P) or teacher (T) account, or anyone at all (public), can call.</summary>
        private static async Task<string> ReachAsync(ControllerActionDescriptor action, ClaimsPrincipal parent, ClaimsPrincipal teacher)
        {
            var authorize = action.EndpointMetadata.OfType<IAuthorizeData>().ToList();
            if (authorize.Count == 0 || action.EndpointMetadata.OfType<IAllowAnonymous>().Any())
            {
                return "public";
            }

            var policy = (await AuthorizationPolicy.CombineAsync(
                Services.GetRequiredService<IAuthorizationPolicyProvider>(), authorize))!;
            var authorization = Services.GetRequiredService<IAuthorizationService>();
            return ((await authorization.AuthorizeAsync(parent, policy)).Succeeded ? "P" : "")
                + ((await authorization.AuthorizeAsync(teacher, policy)).Succeeded ? "T" : "");
        }

        /// <summary>
        /// Every action a parent, a teacher or an anonymous caller can reach, and why that is safe.
        /// Add a line only after reading the action and finding the ownership check its reason
        /// describes; if there is none, fix the action or limit it to SecurityRules.OfficeRoles.
        /// </summary>
        private static readonly (string Reach, string Why, string Actions)[] Reviewed =
        [
            ("PT", "own account only (caller's id from the token)",
                "AccountDeletion.Cancel AccountDeletion.Mine AccountDeletion.Request Auth.ChangePin Auth.EndViewAs "
                + "Auth.Me FloatingNotes.Create FloatingNotes.Delete FloatingNotes.Mine FloatingNotes.Update "
                + "Menus.GetMyMenu Menus.GetMyOrder Menus.SaveMyOrder Notifications.MarkAllRead Notifications.MarkRead "
                + "Notifications.Mine Sessions.MyCalendarFeedUrl Users.Me Users.MyMeetingRoom "
                + "Users.MyMeetingRoomRecordings Users.MyMeetingRoomShortLink Users.DeleteMyMeetingRoomRecording"),
            ("PT", "own account only; email and department in the body are ignored",
                "Users.UpdateMe"),
            ("PT", "non-admins get only entries they made themselves",
                "AuditLogs.List"),
            ("PT", "own chat history only",
                "Chatbot.Ask Chatbot.History Chatbot.SubmitFeedback"),
            ("PT", "shared reference data, nothing personal",
                "Chatbot.ActiveFaqs Holidays.List Menus.List PermissionModules.List "
                + "Sessions.GetClassroomSettings"),
            ("T", "shared reference data, nothing personal",
                "Curriculum.Course Curriculum.Courses Assessments.Grades"),
            ("PT", "parent: own child; teacher: child in own batch",
                "ChildResults.Get ChildResults.ReportCardPdf"),
            ("PT", "caller must be a participant of the class",
                "Sessions.GetJitsiJoin Sessions.GetPresentation Sessions.DownloadPresentation "
                + "Sessions.UploadPresentation QuizQuestions.ForSession WhiteboardActivities.ForSession ClassLinks.Join"),
            ("PT", "participant only; a named child must be in the class, and a parent's own",
                "Sessions.RecordEngagement"),
            ("PT", "session awards need participation; never written to a child's record",
                "Gamification.Grant"),
            ("PT", "leaderboard scoped to the caller's own classes",
                "Gamification.Leaderboard"),
            ("T", "teacher's own batches and their exams only",
                "Assessments.AddExam Assessments.Batches Assessments.DeleteExam Assessments.EditExam "
                + "Assessments.Exams Assessments.Marks Assessments.Publish Assessments.Ranks Assessments.SaveMarks "
                + "Assessments.Students"),
            ("T", "teacher's own batches only",
                "Batches.ListMyStudents LessonPlans.Add LessonPlans.Delete LessonPlans.Edit LessonPlans.List "
                + "LessonPlans.Options Curriculum.Assess"),
            ("T", "shared queue every teacher may answer, by design: shows parent name and question",
                "Chatbot.Escalations Chatbot.ResolveEscalation"),
            ("T", "teacher's own pay, leave, attendance or uploads only",
                "ClientReports.MyBreakdown Payouts.Mine Payouts.MineSummary LeaveRequests.Cancel LeaveRequests.Mine "
                + "LeaveRequests.MyAllowance LeaveRequests.Submit StaffAttendance.Mine Resources.DownloadMine "
                + "Resources.Mine Resources.UploadMine"),
            ("T", "demos assigned to this teacher only",
                "DemoBookings.Mine DemoBookings.MyFeedback DemoBookings.SubmitFeedback"),
            ("T", "the class's own teacher only",
                "Sessions.AddRecording Sessions.Complete Sessions.EngagementSummary Sessions.FeedbackPending "
                + "Sessions.GetCompletionRequirements Sessions.ListAttendance Sessions.ListMyRecordings "
                + "Sessions.ListRecordings Sessions.MarkNoShow Sessions.Mine Sessions.SubmitTeacherFeedback "
                + "Sessions.UpdateSummary ClassLinks.Save"),
            ("T", "the class's own teacher, for that class's teacher and students only",
                "Sessions.CaptureAttendance"),
            ("T", "staff names for pickers, no contact details",
                "Users.ListTeachers"),
            ("P", "own child's record only",
                "Certificates.Pdf ParentPortal.GetSchedulePreference ParentPortal.SaveSchedulePreference "
                + "ParentStudentRecords.Download ParentStudentRecords.IdCard ParentStudentRecords.Mine "
                + "ParentStudentRecords.Upload ProgressReports.Mine StudentHome.Stars"),
            ("P", "own family's data only",
                "ParentFeedback.Pending ParentFeedback.Submit "
                + "ParentPortal.AcceptTerms ParentPortal.Children ParentPortal.Dashboard ParentPortal.MyRecordings "
                + "ParentPortal.Progress ParentPortal.Referrals ParentPortal.Schedule ParentPortal.SessionRecordings "
                + "ParentPortal.TermsStatus"),
            ("P", "shared reference data, nothing personal", "ParentPortal.PaymentMethods"),
            ("P", "own invoices only",
                "ParentPortal.DownloadInvoice ParentPortal.Invoices ParentPortal.PayInvoice "
                + "ParentPortal.RefreshPayment ParentPortal.StartInlineCheckout "
                + "ParentPortal.VerifyInlineCheckout"),
            ("P", "files shared with this parent or their child's batch only",
                "ParentPortal.DownloadResource ParentPortal.PlayResource ParentPortal.Resources "
                + "ParentPortal.ViewResource"),
            ("P", "own class only; the answer names no other family",
                "Sessions.CancelByParent"),
            ("P", "only an email sent to this parent",
                "Communications.ReplyToBulkEmail"),
            ("P", "own tickets only",
                "SupportTickets.Create SupportTickets.GetMine SupportTickets.ListMine SupportTickets.ReplyMine"),
            ("public", "sign-in and PIN recovery, rate limited",
                "Auth.ForgotPin Auth.Login Auth.ResetPin"),
            ("public", "public form or page, nothing personal returned",
                "AccountDeletion.Public PublicBlog.Get PublicBlog.Image PublicBlog.List PublicBlog.Sitemap "
                + "PublicLeads.Create Store.BookDemo Store.CreateInquiry Store.DemoAvailability Store.Departments "
                + "Store.Plans"),
            ("public", "course picker on the public enrollment form: active course names, type and class count only",
                "Courses.ListOptions"),
            ("public", "a prospective family with no account yet; admission reviews every submission",
                "EnrollmentForms.Submit"),
            ("public", "needs the secret in the academy's private form link; nothing personal returned",
                "TeacherDetails.CheckForm TeacherDetails.Submit"),
            ("public", "only settings marked public",
                "Settings.GetPublic"),
            ("public", "the secret link or signed token is the check",
                "AdmissionPayments.Get AdmissionPayments.Start Certificates.Verify LocalStorage.GetFile "
                + "LocalStorage.PutPart Sessions.GuestJoin Sessions.MyCalendarFeed Users.MeetingRoomGuestJoin "
                + "ClassLinks.GuestJoin"),
            ("public", "emailed demo link; the booking id is the check",
                "DemoBookings.Join"),
            ("public", "recorder only: shared token or IP allow-list",
                "Sessions.FinalizeJibriRecording Sessions.GetRecordingObserverJoin"),
            ("public", "provider webhook, signature or verify token checked",
                "PaymentsWebhook.Cashfree PaymentsWebhook.Razorpay MetaLeads.Receive MetaLeads.Verify "
                + "WhatsAppWebhook.Receive WhatsAppWebhook.Verify"),
        ];

        [Fact]
        public async Task Every_action_a_parent_teacher_or_stranger_can_reach_has_been_reviewed()
        {
            var parent = SignedIn(UserRole.Student, "parent");
            var teacher = SignedIn(UserRole.Teacher, "teacher");
            var actual = new List<string>();
            foreach (var action in Actions())
            {
                var reach = await ReachAsync(action, parent, teacher);
                if (reach.Length > 0)
                {
                    actual.Add($"{action.ControllerName}.{action.MethodInfo.Name} [{reach}]");
                }
            }

            // Not a set: a second overload under a reviewed name needs its own look.
            Assert.Equal(actual.Distinct().Count(), actual.Count);

            var reviewed = Reviewed
                .SelectMany(r => r.Actions.Split(' ').Select(a => $"{a} [{r.Reach}]")).ToList();
            Assert.Equal(reviewed.Distinct().Count(), reviewed.Count);
            var unreviewed = actual.Except(reviewed).Order().ToList();
            var stale = reviewed.Except(actual).Order().ToList();
            Assert.True(unreviewed.Count == 0,
                "Reachable but not reviewed (see Reviewed above): " + string.Join(", ", unreviewed));
            Assert.True(stale.Count == 0,
                "Reviewed but no longer reachable that way, so remove or correct: " + string.Join(", ", stale));
        }
    }
}
