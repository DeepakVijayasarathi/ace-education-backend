using iucs.ace.domain.Entities.Assessments;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using Microsoft.Extensions.Logging;
using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Auditing;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Entities.Communication;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Notes;
using iucs.ace.domain.Entities.Resources;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public class UserDeletionService : IUserDeletionService
    {
        // Cycle-safe and compact: entities here are always loaded AsNoTracking with no
        // .Include(), so every navigation property is already null and gets dropped from the
        // snapshot entirely instead of serializing as a noisy "null" for every relation.
        private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
        {
            ReferenceHandler = ReferenceHandler.IgnoreCycles,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;

        private readonly IFileStorage _fileStorage;
        private readonly ILogger<UserDeletionService>? _logger;

        public UserDeletionService(IUnitOfWork unitOfWork, IAuditLogService auditLog, IFileStorage fileStorage,
            ILogger<UserDeletionService>? logger = null)
        {
            _fileStorage = fileStorage;
            _logger = logger;
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
        }

        public async Task<DataDeletionPreviewDto> PreviewStudentDeletionAsync(Guid childId, CancellationToken cancellationToken = default)
        {
            var child = await _unitOfWork.Repository<Child>().GetByIdAsync(childId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), childId);

            var items = await RunChildCascadeAsync(childId, dryRun: true, Guid.Empty, "Student", childId, Guid.Empty, cancellationToken);
            return ToPreviewDto($"{child.FirstName} {child.LastName}".Trim(), items);
        }

        public async Task<DataDeletionPreviewDto> PreviewParentDeletionAsync(Guid studentUserId, CancellationToken cancellationToken = default)
        {
            var (user, studentProfile) = await LoadParentAsync(studentUserId, cancellationToken);
            var childIds = await _unitOfWork.Repository<Child>().Query()
                .Where(c => c.StudentProfileId == studentProfile.Id).Select(c => c.Id).ToListAsync(cancellationToken);

            var items = new List<(string Table, string Label, int Count)>();
            foreach (var childId in childIds)
            {
                items.AddRange(await RunChildCascadeAsync(childId, dryRun: true, Guid.Empty, "Parent", studentUserId, Guid.Empty, cancellationToken));
            }
            items.AddRange(await RunParentOnlyCascadeAsync(studentUserId, studentProfile.Id, dryRun: true, Guid.Empty, Guid.Empty, cancellationToken));

            // Multiple children each contribute their own "Invoice"/"BatchEnrollment"/... rows —
            // the popup shows one combined count per table for the whole family, not one block
            // per child.
            var merged = items
                .GroupBy(i => (i.Table, i.Label))
                .Select(g => (g.Key.Table, g.Key.Label, Count: g.Sum(x => x.Count)))
                .ToList();

            return ToPreviewDto($"{user.FirstName} {user.LastName}".Trim(), merged);
        }

        public async Task DeleteStudentAsync(Guid childId, Guid deletedByUserId, CancellationToken cancellationToken = default)
        {
            var child = await _unitOfWork.Repository<Child>().GetByIdAsync(childId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), childId);
            var childName = $"{child.FirstName} {child.LastName}".Trim();
            var fileKeys = await DocumentKeysAsync([childId], cancellationToken);

            await _unitOfWork.ExecuteInSerializableTransactionAsync(async token =>
            {
                var batchId = Guid.NewGuid();
                await RunChildCascadeAsync(childId, dryRun: false, batchId, "Student", childId, deletedByUserId, token);

                await _auditLog.StageAsync(
                    AuditAction.Delete, nameof(Child), childId.ToString(),
                    changesJson: $"{{\"hardDelete\":true,\"deletionBatchId\":\"{batchId}\",\"name\":\"{EscapeForJson(childName)}\"}}",
                    cancellationToken: token);

                await _unitOfWork.SaveChangesAsync(token);
                return true;
            }, cancellationToken);
            await _fileStorage.DeleteStoredFilesAsync(fileKeys, _logger);
        }

        public async Task DeleteParentAsync(Guid studentUserId, Guid deletedByUserId, CancellationToken cancellationToken = default)
        {
            var (user, studentProfile) = await LoadParentAsync(studentUserId, cancellationToken);
            var parentName = $"{user.FirstName} {user.LastName}".Trim();
            var childIds = await _unitOfWork.Repository<Child>().Query()
                .Where(c => c.StudentProfileId == studentProfile.Id).Select(c => c.Id).ToListAsync(cancellationToken);
            var fileKeys = await DocumentKeysAsync(childIds, cancellationToken);

            await _unitOfWork.ExecuteInSerializableTransactionAsync(async token =>
            {
                var batchId = Guid.NewGuid();
                foreach (var childId in childIds)
                {
                    await RunChildCascadeAsync(childId, dryRun: false, batchId, "Parent", studentUserId, deletedByUserId, token);
                }
                await RunParentOnlyCascadeAsync(studentUserId, studentProfile.Id, dryRun: false, batchId, deletedByUserId, token);

                await _auditLog.StageAsync(
                    AuditAction.Delete, nameof(User), studentUserId.ToString(),
                    changesJson: $"{{\"hardDelete\":true,\"deletionBatchId\":\"{batchId}\",\"name\":\"{EscapeForJson(parentName)}\",\"childrenDeleted\":{childIds.Count}}}",
                    cancellationToken: token);

                await _unitOfWork.SaveChangesAsync(token);
                return true;
            }, cancellationToken);
            await _fileStorage.DeleteStoredFilesAsync(fileKeys, _logger);
        }

        /// <summary>Includes replaced (soft-deleted) documents.</summary>
        private Task<List<string>> DocumentKeysAsync(List<Guid> childIds, CancellationToken cancellationToken) =>
            _unitOfWork.Repository<StudentDocument>().Query().IgnoreQueryFilters()
                .Where(d => childIds.Contains(d.ChildId)).Select(d => d.FileKey).ToListAsync(cancellationToken);

        public async Task MinimiseDeletionLogAsync(Guid rootEntityId, CancellationToken cancellationToken = default)
        {
            string[] financial = ["Invoice", "PaymentTransaction", "Refund"];
            string[] names = ["User", "Child"];
            var repository = _unitOfWork.Repository<DataDeletionLog>();
            var rows = await repository.TrackedQuery()
                .Where(l => l.RootEntityId == rootEntityId)
                .ToListAsync(cancellationToken);
            var hasFinancial = rows.Any(r => financial.Contains(r.TableName));

            var remove = rows
                .Where(r => !financial.Contains(r.TableName) && !(hasFinancial && names.Contains(r.TableName)))
                .Select(r => r.Id)
                .ToList();
            // An invoice must still say who it was billed to: keep the name and nothing else.
            foreach (var row in rows.Where(r => names.Contains(r.TableName) && !remove.Contains(r.Id)))
            {
                using var json = JsonDocument.Parse(row.DataJson);
                string? Read(string name) => json.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
                row.DataJson = JsonSerializer.Serialize(new { Id = row.RecordId, FirstName = Read("FirstName"), LastName = Read("LastName") });
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await repository.ExecuteHardDeleteAsync(l => remove.Contains(l.Id), cancellationToken);
        }

        private async Task<(User User, StudentProfile StudentProfile)> LoadParentAsync(Guid userId, CancellationToken cancellationToken)
        {
            var user = await _unitOfWork.Repository<User>().GetByIdAsync(userId, cancellationToken)
                ?? throw new NotFoundException(nameof(User), userId);
            if (user.Role != UserRole.Student)
            {
                throw new DomainValidationException("Hard delete is only available for Parent and Student accounts.");
            }
            var studentProfile = await _unitOfWork.Repository<StudentProfile>().FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken)
                ?? throw new DomainValidationException("This account has no parent profile to delete.");
            return (user, studentProfile);
        }

        private static DataDeletionPreviewDto ToPreviewDto(string targetName, IEnumerable<(string Table, string Label, int Count)> items) => new()
        {
            TargetName = targetName,
            Items = items.Select(i => new DataDeletionPreviewItemDto { Table = i.Table, Label = i.Label, Count = i.Count }).ToList(),
        };

        private static string EscapeForJson(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

        /// <summary>
        /// Everything that belongs to exactly one Child: their invoices (and those invoices'
        /// payment/refund trail), subscriptions, batch enrollments, enrollment forms, progress
        /// reports, gamification awards, attendance and engagement records, and their own fee
        /// suspensions — then the Child row itself. Never touches the parent account, siblings,
        /// or shared/common records (Batch, ClassSession, TeacherProfile) those tables also point
        /// at. <paramref name="rootEntityType"/>/<paramref name="rootEntityId"/> let a Parent-level
        /// delete attribute every row here to the ONE parent batch rather than a separate
        /// per-child one.
        /// </summary>
        private async Task<List<(string Table, string Label, int Count)>> RunChildCascadeAsync(
            Guid childId, bool dryRun, Guid batchId, string rootEntityType, Guid rootEntityId, Guid deletedByUserId,
            CancellationToken cancellationToken)
        {
            var results = new List<(string, string, int)>();

            async Task Track<TEntity>(Expression<Func<TEntity, bool>> predicate, string table, string label)
                where TEntity : BaseEntity
            {
                var count = await ProcessAsync(predicate, table, label, dryRun, batchId, rootEntityType, rootEntityId, deletedByUserId, cancellationToken);
                if (count > 0) results.Add((table, label, count));
            }

            var invoiceIds = await _unitOfWork.Repository<Invoice>().Query()
                .Where(i => i.ChildId == childId).Select(i => i.Id).ToListAsync(cancellationToken);

            if (invoiceIds.Count > 0)
            {
                var txnIds = await _unitOfWork.Repository<PaymentTransaction>().Query()
                    .Where(t => invoiceIds.Contains(t.InvoiceId)).Select(t => t.Id).ToListAsync(cancellationToken);

                if (txnIds.Count > 0)
                {
                    await Track<Refund>(r => txnIds.Contains(r.PaymentTransactionId), "Refund", "Refunds");
                    await Track<PaymentTransaction>(t => txnIds.Contains(t.Id), "PaymentTransaction", "Payment transactions");
                }

                if (!dryRun)
                {
                    await DetachInvoiceReferencesAsync(invoiceIds, deletedByUserId, cancellationToken);
                }

                await Track<Invoice>(i => invoiceIds.Contains(i.Id), "Invoice", "Invoices");
            }

            await Track<Subscription>(s => s.ChildId == childId, "Subscription", "Subscriptions");
            await Track<BatchEnrollment>(e => e.ChildId == childId, "BatchEnrollment", "Batch enrollments");
            await Track<EnrollmentForm>(f => f.ChildId == childId, "EnrollmentForm", "Enrollment forms");
            await Track<ChildSchedulePreference>(p => p.ChildId == childId, "ChildSchedulePreference", "Child schedule preferences");
            await Track<ProgressReport>(p => p.ChildId == childId, "ProgressReport", "Progress reports");
            await Track<StudentAward>(a => a.ChildId == childId, "StudentAward", "Gamification awards");
            await Track<SessionAttendance>(a => a.ChildId == childId, "SessionAttendance", "Class attendance records");
            await Track<EngagementEvent>(e => e.ChildId == childId, "EngagementEvent", "Engagement/analytics events");
            // Only this child's OWN fee suspensions -- a family-wide one (ChildId null) is
            // handled once at the parent level (RunParentOnlyCascadeAsync), not duplicated here.
            await Track<FeeSuspension>(f => f.ChildId == childId, "FeeSuspension", "Fee suspensions");

            if (!dryRun)
            {
                // Preserve, don't delete: ClassSessionEventLog is an append-only lifecycle trail
                // ("exists purely to be read, not acted on" -- its own doc comment), the same
                // spirit this whole feature exists to extend. Sever the reference instead so
                // Restrict doesn't block the Child row below; ParticipantName already carries a
                // denormalized snapshot for exactly this "child no longer resolvable" case.
                await _unitOfWork.Repository<ClassSessionEventLog>().ExecuteUpdateAsync(
                    l => l.ChildId == childId,
                    s => s.SetProperty(l => l.ChildId, (Guid?)null),
                    cancellationToken);
            }

            await Track<ScholarshipAward>(x => x.ChildId == childId, "ScholarshipAward", "Scholarship award records");
            await Track<InvoiceDiscount>(x => x.ChildId == childId, "InvoiceDiscount", "Invoice discount records");
            await Track<StudentDocument>(x => x.ChildId == childId, "StudentDocument", "Student document records");
            await Track<AdmissionNumber>(x => x.ChildId == childId, "AdmissionNumber", "Admission number records");
            await Track<ExamMark>(x => x.ChildId == childId, "ExamMark", "Exam mark records");
            await Track<Certificate>(x => x.ChildId == childId, "Certificate", "Certificate records");
            await Track<BatchTransfer>(x => x.ChildId == childId, "BatchTransfer", "Batch transfer records");
            await Track<AlumniRecord>(x => x.ChildId == childId, "AlumniRecord", "Alumni record records");
            await Track<LevelAssessment>(x => x.ChildId == childId, "LevelAssessment", "Level assessments");
            await Track<ParentFeedback>(x => x.ChildId == childId, "ParentFeedback", "Parent feedback");
            if (!dryRun)
            {
                // A support ticket is the parent's: keep it here and only drop the child reference.
                await _unitOfWork.Repository<SupportTicket>().ExecuteUpdateAsync(
                    t => t.ChildId == childId,
                    s => s.SetProperty(t => t.ChildId, (Guid?)null),
                    cancellationToken);
            }
            await Track<Child>(c => c.Id == childId, "Child", "Student record");

            return results;
        }

        /// <summary>
        /// Everything that belongs to the Parent account itself, not to any specific child:
        /// family-level invoices/fee suspensions (ChildId null), enrollment forms submitted
        /// before a child record existed, resource access grants, notifications, chat/floating-
        /// note history, short links, bulk-email records — then the StudentProfile and User rows
        /// themselves. Call after every child has already gone through
        /// <see cref="RunChildCascadeAsync"/>.
        /// </summary>
        private async Task<List<(string Table, string Label, int Count)>> RunParentOnlyCascadeAsync(
            Guid userId, Guid parentProfileId, bool dryRun, Guid batchId, Guid deletedByUserId, CancellationToken cancellationToken)
        {
            var results = new List<(string, string, int)>();
            const string rootType = "Parent";

            async Task Track<TEntity>(Expression<Func<TEntity, bool>> predicate, string table, string label)
                where TEntity : BaseEntity
            {
                var count = await ProcessAsync(predicate, table, label, dryRun, batchId, rootType, userId, deletedByUserId, cancellationToken);
                if (count > 0) results.Add((table, label, count));
            }

            // Family-level invoices (no specific child) and their own payment/refund trail.
            var invoiceIds = await _unitOfWork.Repository<Invoice>().Query()
                .Where(i => i.StudentProfileId == parentProfileId && i.ChildId == null).Select(i => i.Id).ToListAsync(cancellationToken);
            if (invoiceIds.Count > 0)
            {
                var txnIds = await _unitOfWork.Repository<PaymentTransaction>().Query()
                    .Where(t => invoiceIds.Contains(t.InvoiceId)).Select(t => t.Id).ToListAsync(cancellationToken);
                if (txnIds.Count > 0)
                {
                    await Track<Refund>(r => txnIds.Contains(r.PaymentTransactionId), "Refund", "Refunds");
                    await Track<PaymentTransaction>(t => txnIds.Contains(t.Id), "PaymentTransaction", "Payment transactions");
                }
                if (!dryRun)
                {
                    await DetachInvoiceReferencesAsync(invoiceIds, deletedByUserId, cancellationToken);
                }
                await Track<Invoice>(i => invoiceIds.Contains(i.Id), "Invoice", "Invoices");
            }

            await Track<EnrollmentForm>(f => f.StudentProfileId == parentProfileId && f.ChildId == null, "EnrollmentForm", "Enrollment forms");
            // Family-wide fee suspension (no specific child) -- see RunChildCascadeAsync's own note.
            await Track<FeeSuspension>(f => f.StudentProfileId == parentProfileId && f.ChildId == null, "FeeSuspension", "Fee suspensions");
            await Track<ResourceAccess>(r => r.StudentProfileId == parentProfileId, "ResourceAccess", "Resource access grants");
            await Track<ResourceFolderAccess>(r => r.StudentProfileId == parentProfileId, "ResourceFolderAccess", "Resource folder access grants");
            await Track<ParentFeedback>(f => f.StudentUserId == userId, "ParentFeedback", "Parent feedback");
            var ticketIds = await _unitOfWork.Repository<SupportTicket>().Query().IgnoreQueryFilters()
                .Where(t => t.StudentUserId == userId).Select(t => t.Id).ToListAsync(cancellationToken);
            await Track<SupportTicketMessage>(m => ticketIds.Contains(m.SupportTicketId) || m.AuthorUserId == userId, "SupportTicketMessage", "Support ticket messages");
            await Track<SupportTicket>(t => t.StudentUserId == userId, "SupportTicket", "Support tickets");
            if (!dryRun)
            {
                await _unitOfWork.Repository<Lead>().ExecuteUpdateAsync(
                    l => l.ReferrerParentProfileId == parentProfileId,
                    s => s.SetProperty(l => l.ReferrerParentProfileId, (Guid?)null),
                    cancellationToken);

                // The family's own enquiries stay for the marketing figures, without the child's name or what the bot noted.
                var account = await _unitOfWork.Repository<User>().Query()
                    .Where(u => u.Id == userId).Select(u => new { u.Phone, u.Email }).FirstAsync(cancellationToken);
                var enquiries = await LeadDemoLink.FamilyAsync(
                    _unitOfWork.Repository<Lead>().Query(), account.Phone, account.Email, cancellationToken);
                var notes = await _unitOfWork.Repository<Lead>().Query()
                    .Where(l => enquiries.Contains(l.Id)).Select(l => new { l.Id, l.Notes }).ToListAsync(cancellationToken);
                foreach (var enquiry in notes)
                {
                    var kept = LeadDemoLink.WithoutBotLines(enquiry.Notes);
                    await _unitOfWork.Repository<Lead>().ExecuteUpdateAsync(
                        l => l.Id == enquiry.Id,
                        // Marked as changed, so a lead still open on a screen can't write the name back.
                        s => s.SetProperty(l => l.ChildName, (string?)null).SetProperty(l => l.Notes, kept).SetProperty(l => l.UpdatedAtUtc, DateTime.UtcNow),
                        cancellationToken);
                }
            }

            await Track<Notification>(n => n.RecipientUserId == userId, "Notification", "Notifications");
            await Track<ChatMessage>(m => m.UserId == userId, "ChatMessage", "Chatbot conversation history");
            await Track<ChatEscalation>(e => e.UserId == userId, "ChatEscalation", "Escalated chatbot questions");
            await Track<FloatingNote>(n => n.UserId == userId, "FloatingNote", "Personal notes");
            await Track<ShortLink>(s => s.CreatedByUserId == userId, "ShortLink", "Short links created");
            await Track<BulkEmailRecipient>(r => r.RecipientUserId == userId, "BulkEmailRecipient", "Bulk email deliveries");
            await Track<BulkEmailReply>(r => r.StudentUserId == userId, "BulkEmailReply", "Bulk email replies");
            await Track<WhatsAppCampaignMessage>(m => m.RecipientUserId == userId, "WhatsAppCampaignMessage", "WhatsApp campaign messages");
            await Track<PinResetToken>(t => t.UserId == userId, "PinResetToken", "PIN reset requests");
            await Track<AccessRequest>(r => r.RequestedByUserId == userId, "AccessRequest", "Access requests");
            // SubAdminPermission never applies to a Parent-role account, kept for completeness —
            // this account's own Role already routed it here, not the Sub Admin permission path.
            await Track<SubAdminPermission>(p => p.UserId == userId, "SubAdminPermission", "Sub Admin permission grants");

            if (!dryRun)
            {
                // Preserve, don't delete -- same reasoning as RunChildCascadeAsync's ClassSessionEventLog
                // detach. A ChatEscalation this user merely RESOLVED (not asked) belongs to someone
                // else's question and must survive; only sever the resolver reference.
                await _unitOfWork.Repository<ClassSessionEventLog>().ExecuteUpdateAsync(
                    l => l.UserId == userId,
                    s => s.SetProperty(l => l.UserId, (Guid?)null),
                    cancellationToken);
                await _unitOfWork.Repository<ChatEscalation>().ExecuteUpdateAsync(
                    e => e.ResolvedByUserId == userId,
                    s => s.SetProperty(e => e.ResolvedByUserId, (Guid?)null).SetProperty(e => e.UpdatedAtUtc, DateTime.UtcNow).SetProperty(e => e.UpdatedBy, deletedByUserId),
                    cancellationToken);
            }

            await Track<StudentProfile>(p => p.Id == parentProfileId, "StudentProfile", "Parent profile");
            await Track<User>(u => u.Id == userId, "User", "Account");

            return results;
        }

        /// <summary>
        /// Sever (never delete) FeeSuspension/DemoBooking rows still pointing at an invoice
        /// that's about to be removed -- both represent something independent of this specific
        /// child/invoice (a family-wide suspension, a lead's demo booking) and must survive the
        /// invoice they happened to reference going away.
        /// </summary>
        private async Task DetachInvoiceReferencesAsync(List<Guid> invoiceIds, Guid deletedByUserId, CancellationToken cancellationToken)
        {
            await _unitOfWork.Repository<FeeSuspension>().ExecuteUpdateAsync(
                f => f.InvoiceId != null && invoiceIds.Contains(f.InvoiceId!.Value),
                s => s.SetProperty(f => f.InvoiceId, (Guid?)null).SetProperty(f => f.UpdatedAtUtc, DateTime.UtcNow).SetProperty(f => f.UpdatedBy, deletedByUserId),
                cancellationToken);
            await _unitOfWork.Repository<DemoBooking>().ExecuteUpdateAsync(
                d => d.InvoiceId != null && invoiceIds.Contains(d.InvoiceId!.Value),
                s => s.SetProperty(d => d.InvoiceId, (Guid?)null).SetProperty(d => d.UpdatedAtUtc, DateTime.UtcNow).SetProperty(d => d.UpdatedBy, deletedByUserId),
                cancellationToken);
        }

        /// <summary>
        /// One table's worth of work: count the matching rows (always — both preview and real
        /// runs need the count), and when <paramref name="dryRun"/> is false, snapshot each one
        /// into DataDeletionLog and then actually remove them. Sharing this one body between
        /// preview and delete is deliberate — the two must never be able to drift apart and show
        /// a popup that doesn't match what actually gets deleted.
        /// </summary>
        private async Task<int> ProcessAsync<TEntity>(
            Expression<Func<TEntity, bool>> predicate,
            string table,
            string label,
            bool dryRun,
            Guid batchId,
            string rootEntityType,
            Guid rootEntityId,
            Guid deletedByUserId,
            CancellationToken cancellationToken)
            where TEntity : BaseEntity
        {
            var repository = _unitOfWork.Repository<TEntity>();
            var rows = await repository.ListForHardDeleteAsync(predicate, cancellationToken);
            if (rows.Count == 0)
            {
                return 0;
            }

            if (!dryRun)
            {
                var logRepository = _unitOfWork.Repository<DataDeletionLog>();
                foreach (var row in rows)
                {
                    await logRepository.AddAsync(new DataDeletionLog
                    {
                        DeletionBatchId = batchId,
                        RootEntityType = rootEntityType,
                        RootEntityId = rootEntityId,
                        TableName = table,
                        RecordId = row.Id,
                        DataJson = JsonSerializer.Serialize(row, SnapshotJsonOptions),
                        DeletedByUserId = deletedByUserId,
                    }, cancellationToken);
                }

                await repository.ExecuteHardDeleteAsync(predicate, cancellationToken);
            }

            return rows.Count;
        }
    }
}
