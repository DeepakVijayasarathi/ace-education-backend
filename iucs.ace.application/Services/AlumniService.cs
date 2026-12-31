using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Alumni;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public class AlumniService : IAlumniService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;

        public AlumniService(IUnitOfWork unitOfWork, IAuditLogService auditLog)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
        }

        public async Task<IReadOnlyList<AlumniDto>> ListAsync(string? search, AlumniStatus? status, CancellationToken cancellationToken = default)
        {
            var query = _unitOfWork.Repository<AlumniRecord>().Query();
            if (status.HasValue)
            {
                query = query.Where(a => a.Status == status.Value);
            }

            var records = await query.OrderByDescending(a => a.LeftOn).ToListAsync(cancellationToken);
            var childIds = records.Select(a => a.ChildId).ToList();
            var children = await _unitOfWork.Repository<Child>().Query()
                .Include(c => c.StudentProfile).ThenInclude(p => p.User)
                .Where(c => childIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, cancellationToken);

            var rows = records.Where(a => children.ContainsKey(a.ChildId)).Select(a => ToDto(a, children[a.ChildId]));
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                rows = rows.Where(r => new[] { r.ChildName, r.ParentName, r.ParentEmail, r.ParentPhone, r.LastCourses, r.LastBatches }
                    .Any(v => v?.Contains(term, StringComparison.OrdinalIgnoreCase) == true));
            }

            return rows.ToList();
        }

        public async Task<string> ExportCsvAsync(string? search, AlumniStatus? status, CancellationToken cancellationToken = default)
        {
            var rows = await ListAsync(search, status, cancellationToken);
            string[] headers = ["Child", "Age", "Parent", "ParentEmail", "ParentPhone", "Status", "LeftOn", "Courses", "Batches", "Notes"];
            return CsvWriter.BuildCsv(headers, rows.Select(r => new List<string?>
            {
                r.ChildName,
                r.Age?.ToString(),
                r.ParentName,
                r.ParentEmail,
                r.ParentPhone,
                r.Status == AlumniStatus.PassedOut ? "Passed out" : "Left",
                r.LeftOn.ToString("yyyy-MM-dd"),
                r.LastCourses,
                r.LastBatches,
                r.Notes,
            }));
        }

        public async Task<AlumniDto> MarkAsync(MarkAlumniRequest request, CancellationToken cancellationToken = default)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var leftOn = request.LeftOn ?? today;
            // One day of slack: India is ahead of UTC.
            if (leftOn > today.AddDays(1))
            {
                throw new DomainValidationException("The leaving date can't be in the future.");
            }

            // Tracked (Query() is AsNoTracking).
            var child = await _unitOfWork.Repository<Child>().FirstOrDefaultAsync(c => c.Id == request.ChildId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), request.ChildId);
            if (await _unitOfWork.Repository<AlumniRecord>().ExistsAsync(a => a.ChildId == child.Id, cancellationToken))
            {
                throw new ConflictException($"{child.FirstName} is already in the alumni list.");
            }

            var enrollments = await _unitOfWork.Repository<BatchEnrollment>().TrackedQuery()
                .Where(e => e.ChildId == child.Id && e.Status == EnrollmentStatus.Active)
                .ToListAsync(cancellationToken);
            var batchIds = enrollments.Select(e => e.BatchId).ToList();
            var batches = await _unitOfWork.Repository<Batch>().Query()
                .Include(b => b.Course)
                .Where(b => batchIds.Contains(b.Id))
                .ToListAsync(cancellationToken);

            foreach (var enrollment in enrollments)
            {
                enrollment.Status = request.Status == AlumniStatus.PassedOut ? EnrollmentStatus.Completed : EnrollmentStatus.Withdrawn;
            }

            var warnings = new List<string>();
            var subscriptions = await _unitOfWork.Repository<Subscription>().TrackedQuery()
                .Where(s => s.ChildId == child.Id && s.Status == SubscriptionStatus.Active)
                .ToListAsync(cancellationToken);
            if (subscriptions.Count > 0)
            {
                if (request.StopBilling)
                {
                    // Expired rather than Cancelled: cancelling would also void invoices still owed.
                    foreach (var subscription in subscriptions)
                    {
                        subscription.Status = SubscriptionStatus.Expired;
                        subscription.NextBillingAtUtc = null;
                    }
                }
                else
                {
                    warnings.Add($"{subscriptions.Count} fee plan(s) are still active and will keep billing.");
                }
            }

            if (await _unitOfWork.Repository<Invoice>().ExistsAsync(
                    i => i.ChildId == child.Id
                        && (i.Status == InvoiceStatus.Pending || i.Status == InvoiceStatus.PartiallyPaid || i.Status == InvoiceStatus.Overdue),
                    cancellationToken))
            {
                warnings.Add("There are unpaid invoices. They were left as they are; settle or cancel them in Billing.");
            }

            var now = DateTime.UtcNow;
            foreach (var batch in batches)
            {
                if (!await _unitOfWork.Repository<BatchEnrollment>().ExistsAsync(
                        e => e.BatchId == batch.Id && e.ChildId != child.Id && e.Status == EnrollmentStatus.Active, cancellationToken)
                    && await _unitOfWork.Repository<ClassSession>().ExistsAsync(
                        s => s.BatchId == batch.Id && s.Status == SessionStatus.Scheduled && s.ScheduledStartAtUtc > now, cancellationToken))
                {
                    warnings.Add($"'{batch.Name}' has no students left but still has upcoming classes. Cancel them from Batches.");
                }
            }

            child.IsActive = false;
            var record = new AlumniRecord
            {
                ChildId = child.Id,
                Status = request.Status,
                LeftOn = leftOn,
                Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
                LastCourses = Join(batches.Select(b => b.Course.Name)),
                LastBatches = Join(batches.Select(b => b.Name)),
            };
            await _unitOfWork.Repository<AlumniRecord>().AddAsync(record, cancellationToken);
            await _auditLog.StageAsync(AuditAction.Update, nameof(Child), child.Id.ToString(),
                changesJson: $"{{\"alumni\":\"{request.Status}\",\"batchesLeft\":{enrollments.Count}}}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            var parent = await _unitOfWork.Repository<StudentProfile>().Query()
                .Include(p => p.User)
                .FirstOrDefaultAsync(p => p.Id == child.StudentProfileId, cancellationToken);
            var dto = ToDto(record, child, parent?.User);
            dto.Warnings = warnings;
            return dto;
        }

        public async Task RestoreAsync(Guid childId, CancellationToken cancellationToken = default)
        {
            var record = await _unitOfWork.Repository<AlumniRecord>().FirstOrDefaultAsync(a => a.ChildId == childId, cancellationToken)
                ?? throw new NotFoundException("This child is not in the alumni list.");
            var child = await _unitOfWork.Repository<Child>().FirstOrDefaultAsync(c => c.Id == childId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), childId);

            child.IsActive = true;
            _unitOfWork.Repository<AlumniRecord>().Remove(record);
            await _auditLog.StageAsync(AuditAction.Update, nameof(Child), child.Id.ToString(),
                changesJson: "{\"alumni\":\"restored\"}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private static string? Join(IEnumerable<string> values)
        {
            var text = string.Join(", ", values.Distinct());
            return text.Length == 0 ? null : text.Length > 500 ? text[..500] : text;
        }

        private static AlumniDto ToDto(AlumniRecord record, Child child, User? parent = null)
        {
            parent ??= child.StudentProfile?.User;
            return new AlumniDto
            {
                Id = record.Id,
                ChildId = child.Id,
                ChildName = $"{child.FirstName} {child.LastName}".Trim(),
                Age = AgeInYears.From(child.DateOfBirth),
                ParentName = parent is null ? "—" : $"{parent.FirstName} {parent.LastName}".Trim(),
                ParentEmail = parent?.Email,
                ParentPhone = parent?.Phone,
                Status = record.Status,
                LeftOn = record.LeftOn,
                Notes = record.Notes,
                LastCourses = record.LastCourses,
                LastBatches = record.LastBatches,
            };
        }
    }
}
