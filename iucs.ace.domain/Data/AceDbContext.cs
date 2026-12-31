using System.Linq.Expressions;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Auditing;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Entities.Communication;
using iucs.ace.domain.Entities.Integrations;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Navigation;
using iucs.ace.domain.Entities.Notes;
using iucs.ace.domain.Entities.Payouts;
using iucs.ace.domain.Entities.Activities;
using iucs.ace.domain.Entities.Quizzes;
using iucs.ace.domain.Entities.Resources;
using iucs.ace.domain.Entities.Settings;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Entities.Assessments;
using iucs.ace.domain.Entities.WhatsApp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Npgsql.NameTranslation;

namespace iucs.ace.domain.Data
{
    public class AceDbContext : DbContext
    {
        public AceDbContext(DbContextOptions<AceDbContext> options)
            : base(options)
        {
        }

        // Users & access control
        public DbSet<User> Users => Set<User>();
        public DbSet<StudentProfile> StudentProfiles => Set<StudentProfile>();
        public DbSet<TeacherProfile> TeacherProfiles => Set<TeacherProfile>();
        public DbSet<Child> Children => Set<Child>();
        public DbSet<ChildSchedulePreference> ChildSchedulePreferences => Set<ChildSchedulePreference>();
        public DbSet<SubAdminPermission> SubAdminPermissions => Set<SubAdminPermission>();
        public DbSet<RoleDefinition> RoleDefinitions => Set<RoleDefinition>();
        public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
        public DbSet<PermissionModuleDefinition> PermissionModuleDefinitions => Set<PermissionModuleDefinition>();
        public DbSet<PinResetToken> PinResetTokens => Set<PinResetToken>();
        public DbSet<AccessRequest> AccessRequests => Set<AccessRequest>();

        // Academics
        public DbSet<Department> Departments => Set<Department>();
        public DbSet<CourseCategory> CourseCategories => Set<CourseCategory>();
        public DbSet<Course> Courses => Set<Course>();
        public DbSet<Batch> Batches => Set<Batch>();
        public DbSet<BatchEnrollment> BatchEnrollments => Set<BatchEnrollment>();
        public DbSet<EnrollmentForm> EnrollmentForms => Set<EnrollmentForm>();
        public DbSet<Holiday> Holidays => Set<Holiday>();
        public DbSet<LeaveRequest> LeaveRequests => Set<LeaveRequest>();
        public DbSet<LeaveCancellationReport> LeaveCancellationReports => Set<LeaveCancellationReport>();
        public DbSet<LeaveRequestSession> LeaveRequestSessions => Set<LeaveRequestSession>();
        public DbSet<LeaveAllowance> LeaveAllowances => Set<LeaveAllowance>();

        // Sessions
        public DbSet<ClassSession> ClassSessions => Set<ClassSession>();
        public DbSet<SessionAttendance> SessionAttendances => Set<SessionAttendance>();
        public DbSet<SessionRecording> SessionRecordings => Set<SessionRecording>();

        public DbSet<PersonalRoomRecording> PersonalRoomRecordings => Set<PersonalRoomRecording>();

        public DbSet<SessionPresentation> SessionPresentations => Set<SessionPresentation>();
        public DbSet<EngagementEvent> EngagementEvents => Set<EngagementEvent>();
        public DbSet<StudentAward> StudentAwards => Set<StudentAward>();
        public DbSet<ClassSessionEventLog> ClassSessionEventLogs => Set<ClassSessionEventLog>();

        // Quizzes
        public DbSet<QuizQuestion> QuizQuestions => Set<QuizQuestion>();
        public DbSet<QuizQuestionOption> QuizQuestionOptions => Set<QuizQuestionOption>();

        // Whiteboard Activities
        public DbSet<WhiteboardActivityTemplate> WhiteboardActivityTemplates => Set<WhiteboardActivityTemplate>();
        public DbSet<WhiteboardActivityItem> WhiteboardActivityItems => Set<WhiteboardActivityItem>();

        // Admission
        public DbSet<DemoBooking> DemoBookings => Set<DemoBooking>();
        public DbSet<DemoParticipant> DemoParticipants => Set<DemoParticipant>();
        public DbSet<DemoFeedback> DemoFeedbacks => Set<DemoFeedback>();
        public DbSet<ParentFeedback> ParentFeedbacks => Set<ParentFeedback>();
        public DbSet<StoreInquiry> StoreInquiries => Set<StoreInquiry>();

        // Marketing
        public DbSet<Lead> Leads => Set<Lead>();
        public DbSet<BlogPost> BlogPosts => Set<BlogPost>();
        public DbSet<BlogImage> BlogImages => Set<BlogImage>();

        // Billing
        public DbSet<PaymentAccount> PaymentAccounts => Set<PaymentAccount>();
        public DbSet<PackagePlan> PackagePlans => Set<PackagePlan>();
        public DbSet<Subscription> Subscriptions => Set<Subscription>();
        public DbSet<Invoice> Invoices => Set<Invoice>();
        public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
        public DbSet<Refund> Refunds => Set<Refund>();
        public DbSet<CurriculumLevel> CurriculumLevels => Set<CurriculumLevel>();
        public DbSet<LevelAssessment> LevelAssessments => Set<LevelAssessment>();
        public DbSet<InvoiceInstallment> InvoiceInstallments => Set<InvoiceInstallment>();
        public DbSet<FeeSuspension> FeeSuspensions => Set<FeeSuspension>();

        // Payouts
        public DbSet<PayoutRate> PayoutRates => Set<PayoutRate>();
        public DbSet<Payout> Payouts => Set<Payout>();
        public DbSet<PayoutItem> PayoutItems => Set<PayoutItem>();
        public DbSet<StaffCompensationSetting> StaffCompensationSettings => Set<StaffCompensationSetting>();
        public DbSet<ManualCollection> ManualCollections => Set<ManualCollection>();
        public DbSet<StaffPayout> StaffPayouts => Set<StaffPayout>();

        public DbSet<PayoutChange> PayoutChanges => Set<PayoutChange>();

        // Resources
        public DbSet<Resource> Resources => Set<Resource>();
        public DbSet<ResourceAccess> ResourceAccesses => Set<ResourceAccess>();
        public DbSet<ResourceBatchVisibility> ResourceBatchVisibilities => Set<ResourceBatchVisibility>();
        public DbSet<ResourceFolder> ResourceFolders => Set<ResourceFolder>();
        public DbSet<ResourceFolderAccess> ResourceFolderAccesses => Set<ResourceFolderAccess>();
        public DbSet<ResourceFolderBatchAccess> ResourceFolderBatchAccesses => Set<ResourceFolderBatchAccess>();

        // Communication & auditing
        public DbSet<Notification> Notifications => Set<Notification>();
        public DbSet<BulkEmailBlast> BulkEmailBlasts => Set<BulkEmailBlast>();
        public DbSet<BulkEmailRecipient> BulkEmailRecipients => Set<BulkEmailRecipient>();
        public DbSet<BulkEmailReply> BulkEmailReplies => Set<BulkEmailReply>();
        public DbSet<SupportTicket> SupportTickets => Set<SupportTicket>();
        public DbSet<SupportTicketMessage> SupportTicketMessages => Set<SupportTicketMessage>();
        public DbSet<StaffLeaveRequest> StaffLeaveRequests => Set<StaffLeaveRequest>();
        public DbSet<EmailTemplate> EmailTemplates => Set<EmailTemplate>();
        public DbSet<ProgressReport> ProgressReports => Set<ProgressReport>();
        public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
        public DbSet<DataDeletionLog> DataDeletionLogs => Set<DataDeletionLog>();

        // "Ask a Doubt" chatbot
        public DbSet<ChatFaq> ChatFaqs => Set<ChatFaq>();
        public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
        public DbSet<ChatEscalation> ChatEscalations => Set<ChatEscalation>();

        // Notes
        public DbSet<FloatingNote> FloatingNotes => Set<FloatingNote>();

        // Platform configuration
        public DbSet<AppSetting> AppSettings => Set<AppSetting>();
        public DbSet<MenuItem> MenuItems => Set<MenuItem>();
        public DbSet<Integration> Integrations => Set<Integration>();
        public DbSet<WhatsAppBotSettings> WhatsAppBotSettings => Set<WhatsAppBotSettings>();
        public DbSet<WhatsAppMenuAnswer> WhatsAppMenuAnswers => Set<WhatsAppMenuAnswer>();
        public DbSet<WhatsAppInboundMessage> WhatsAppInboundMessages => Set<WhatsAppInboundMessage>();
        public DbSet<WhatsAppCampaign> WhatsAppCampaigns => Set<WhatsAppCampaign>();
        public DbSet<WhatsAppCampaignMessage> WhatsAppCampaignMessages => Set<WhatsAppCampaignMessage>();
        public DbSet<WhatsAppInterestForm> WhatsAppInterestForms => Set<WhatsAppInterestForm>();
        public DbSet<WhatsAppOptOut> WhatsAppOptOuts => Set<WhatsAppOptOut>();
        public DbSet<WhatsAppComplianceLog> WhatsAppComplianceLogs => Set<WhatsAppComplianceLog>();
        public DbSet<DocumentRequirement> DocumentRequirements => Set<DocumentRequirement>();
        public DbSet<StudentDocument> StudentDocuments => Set<StudentDocument>();
        public DbSet<AdmissionNumber> AdmissionNumbers => Set<AdmissionNumber>();
        public DbSet<GradeBand> GradeBands => Set<GradeBand>();
        public DbSet<Exam> Exams => Set<Exam>();
        public DbSet<ExamMark> ExamMarks => Set<ExamMark>();
        public DbSet<Certificate> Certificates => Set<Certificate>();
        public DbSet<LessonPlan> LessonPlans => Set<LessonPlan>();
        public DbSet<ScholarshipScheme> ScholarshipSchemes => Set<ScholarshipScheme>();
        public DbSet<ScholarshipAward> ScholarshipAwards => Set<ScholarshipAward>();
        public DbSet<InvoiceDiscount> InvoiceDiscounts => Set<InvoiceDiscount>();
        public DbSet<PaymentPromise> PaymentPromises => Set<PaymentPromise>();
        public DbSet<ExpenseCategory> ExpenseCategories => Set<ExpenseCategory>();
        public DbSet<Expense> Expenses => Set<Expense>();
        public DbSet<StaffAttendance> StaffAttendances => Set<StaffAttendance>();
        public DbSet<BatchTransfer> BatchTransfers => Set<BatchTransfer>();
        public DbSet<AlumniRecord> AlumniRecords => Set<AlumniRecord>();
        public DbSet<ShortLink> ShortLinks => Set<ShortLink>();
        public DbSet<TeacherDetail> TeacherDetails => Set<TeacherDetail>();
        public DbSet<AccountDeletionRequest> AccountDeletionRequests => Set<AccountDeletionRequest>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.Properties<decimal>().HavePrecision(12, 2);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            // Exchange rates need more places than money does.
            modelBuilder.Entity<iucs.ace.domain.Entities.Billing.Invoice>().Property(i => i.InrRate).HasPrecision(14, 6);
            modelBuilder.ApplyConfigurationsFromAssembly(typeof(AceDbContext).Assembly);

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                // Persist enums as readable strings so the schema is self-documenting
                foreach (var property in entityType.GetProperties())
                {
                    var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                    if (clrType.IsEnum)
                    {
                        var converterType = typeof(EnumToStringConverter<>).MakeGenericType(clrType);
                        property.SetValueConverter((ValueConverter)Activator.CreateInstance(converterType)!);
                        property.SetMaxLength(64);
                    }
                }

                // Restrict by default: deletes must never cascade through academic or financial history
                foreach (var foreignKey in entityType.GetForeignKeys())
                {
                    foreignKey.DeleteBehavior = DeleteBehavior.Restrict;
                }

                if (typeof(BaseEntity).IsAssignableFrom(entityType.ClrType) && entityType.BaseType is null)
                {
                    // Soft-delete filter applied uniformly to every BaseEntity-derived table
                    var parameter = Expression.Parameter(entityType.ClrType, "e");
                    var body = Expression.Not(Expression.Property(parameter, nameof(BaseEntity.IsDeleted)));
                    modelBuilder.Entity(entityType.ClrType).HasQueryFilter(Expression.Lambda(body, parameter));

                    // Unique keys must only bind live rows, otherwise a soft-deleted row
                    // (e.g. a deleted user's email) blocks re-creation forever
                    foreach (var index in entityType.GetIndexes())
                    {
                        if (index.IsUnique && index.GetFilter() is null)
                        {
                            // Raw SQL: must use the final snake_case column name,
                            // SnakeCaseDatabase cannot rewrite filter strings
                            index.SetFilter("\"is_deleted\" = FALSE");
                        }
                    }
                }
            }

            SnakeCaseDatabase(modelBuilder);
        }

        #region Private Method
        private void SnakeCaseDatabase(ModelBuilder modelBuilder)
        {
            var mapper = new NpgsqlSnakeCaseNameTranslator();
            foreach (var entity in modelBuilder.Model.GetEntityTypes())
            {
                entity.SetTableName(mapper.TranslateMemberName(entity.GetTableName()!));

                foreach (var property in entity.GetProperties())
                {
                    property.SetColumnName(mapper.TranslateMemberName(property.Name));
                }

                foreach (var key in entity.GetKeys())
                {
                    key.SetName(mapper.TranslateMemberName(key.GetName()!));
                }

                foreach (var fk in entity.GetForeignKeys())
                {
                    fk.SetConstraintName(mapper.TranslateMemberName(fk.GetConstraintName()!));
                }

                foreach (var index in entity.GetIndexes())
                {
                    index.SetDatabaseName(mapper.TranslateMemberName(index.GetDatabaseName()!));
                }
            }
        }
        #endregion
    }
}
