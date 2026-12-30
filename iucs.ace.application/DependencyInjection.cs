using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Helper;
using iucs.ace.application.Services;
using iucs.ace.domain.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace iucs.ace.application
{
    public static class DependencyInjection
    {
        // MonitoringOptions is bound in the API layer's Program.cs (like JwtOptions) — this
        // project doesn't reference the config-binder package needed for the IConfiguration
        // overload of Configure<T>.
        public static IServiceCollection AddApplication(this IServiceCollection services)
        {
            services.AddScoped<IMonitoringService, MonitoringService>();
            services.AddScoped<IServerLogService, ServerLogService>();
            services.AddScoped<IDatabaseBackupService, DatabaseBackupService>();
            services.AddScoped<IBurstWorkerUsageService, BurstWorkerUsageService>();
            services.AddScoped<IRecordingPipelineService, RecordingPipelineService>();
            services.AddScoped<ICallQualityIncidentService, CallQualityIncidentService>();
            services.AddScoped<IBurstWorkerControlService, BurstWorkerControlService>();
            services.AddScoped<IServerControlService, ServerControlService>();
            services.AddSingleton<IClassroomPresenceTracker, ClassroomPresenceTracker>();
            services.AddSingleton<IPasswordHasher, BcryptPasswordHasher>();
            services.AddSingleton<IPinVault, AesGcmPinVault>();
            services.AddScoped<IAuditLogService, AuditLogService>();
            services.AddScoped<IShortLinkService, ShortLinkService>();
            services.AddScoped<INotificationService, NotificationService>();
            services.AddScoped<IEmailTemplateService, EmailTemplateService>();
            services.AddScoped<IAuthService, AuthService>();
            services.AddScoped<IUserService, UserService>();
            services.AddScoped<ICourseService, CourseService>();
            services.AddScoped<IDepartmentService, DepartmentService>();
            services.AddScoped<IBatchService, BatchService>();
            services.AddScoped<ISessionService, SessionService>();
            services.AddScoped<IClassLinkService, ClassLinkService>();
            services.AddScoped<IWhatsAppChatService, WhatsAppChatService>();
            services.AddScoped<IWhatsAppBotService, WhatsAppBotService>();
            services.AddScoped<IWhatsAppCampaignService, WhatsAppCampaignService>();
            services.AddScoped<IStudentRecordsService, StudentRecordsService>();
            services.AddScoped<IAssessmentService, AssessmentService>();
            services.AddScoped<ICertificateService, CertificateService>();
            services.AddScoped<ILessonPlanService, LessonPlanService>();
            services.AddScoped<IScholarshipService, ScholarshipService>();
            services.AddScoped<IPaymentPromiseService, PaymentPromiseService>();
            services.AddScoped<IExpenseService, ExpenseService>();
            services.AddScoped<IStaffAttendanceService, StaffAttendanceService>();
            services.AddScoped<IAlumniService, AlumniService>();
            services.AddScoped<IStudentHomeService, StudentHomeService>();
            services.AddScoped<IDemoBookingService, DemoBookingService>();
            // Added to the context the API registers, so every save keeps enquiries in step with their demo.
            services.AddSingleton<LeadStageInterceptor>();
            services.ConfigureDbContext<AceDbContext>((provider, options) =>
                options.AddInterceptors(provider.GetRequiredService<LeadStageInterceptor>()));
            services.AddScoped<IResourceService, ResourceService>();
            services.AddScoped<IGamificationService, GamificationService>();
            services.AddScoped<IBillingService, BillingService>();
            services.AddScoped<IPayoutService, PayoutService>();
            services.AddScoped<IStaffPayoutService, StaffPayoutService>();
            services.AddScoped<IProgressReportService, ProgressReportService>();
            services.AddScoped<IParentFeedbackService, ParentFeedbackService>();
            services.AddScoped<IResourceFolderService, ResourceFolderService>();
            services.AddScoped<IStoreService, StoreService>();
            services.AddScoped<ILeadService, LeadService>();
            services.AddScoped<IBlogService, BlogService>();
            services.AddScoped<ICurriculumService, CurriculumService>();
            services.AddScoped<IRenewalService, RenewalService>();
            services.AddScoped<IReferralService, ReferralService>();
            services.AddScoped<IInstallmentService, InstallmentService>();
            services.AddScoped<IAcademicOpsService, AcademicOpsService>();
            services.AddScoped<ILeaveCancellationReportService, LeaveCancellationReportService>();
            services.AddScoped<IClassSessionEventLogService, ClassSessionEventLogService>();
            services.AddScoped<IClassSessionLogService, ClassSessionLogService>();
            services.AddScoped<IEnrollmentService, EnrollmentService>();
            services.AddScoped<IChildSchedulePreferenceService, ChildSchedulePreferenceService>();
            services.AddScoped<IManualAdmissionService, ManualAdmissionService>();
            services.AddScoped<IAdmissionPaymentService, AdmissionPaymentService>();
            services.AddScoped<IUserDeletionService, UserDeletionService>();
            services.AddScoped<ITeacherDetailsService, TeacherDetailsService>();
            services.AddScoped<IAccountDeletionService, AccountDeletionService>();
            services.AddScoped<IParentPortalService, ParentPortalService>();
            services.AddScoped<IReportsService, ReportsService>();
            services.AddScoped<IBusinessOverviewService, BusinessOverviewService>();
            services.AddScoped<IClientReportsService, ClientReportsService>();
            services.AddScoped<ISettingsService, SettingsService>();
            services.AddScoped<IMenuService, MenuService>();
            services.AddScoped<IRoleService, RoleService>();
            services.AddScoped<IPermissionModuleService, PermissionModuleService>();
            services.AddScoped<IIntegrationService, IntegrationService>();
            services.AddScoped<IFloatingNoteService, FloatingNoteService>();
            services.AddScoped<IAccessRequestService, AccessRequestService>();
            services.AddScoped<IQuizQuestionService, QuizQuestionService>();
            services.AddScoped<IWhiteboardActivityService, WhiteboardActivityService>();
            services.AddScoped<IChatbotService, ChatbotService>();
            services.AddScoped<ISupportTicketService, SupportTicketService>();
            services.AddScoped<IStaffLeaveService, StaffLeaveService>();
            return services;
        }
    }
}
