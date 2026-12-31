using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Batches;
using iucs.ace.application.Helper;
using iucs.ace.application.Mappings;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public class BatchService : IBatchService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;
        private readonly INotificationService _notificationService;

        public BatchService(IUnitOfWork unitOfWork, IAuditLogService auditLog, INotificationService notificationService)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
            _notificationService = notificationService;
        }

        public async Task<IReadOnlyList<BatchDto>> ListAsync(BatchStatus? status, CancellationToken cancellationToken = default)
        {
            // No Include(Enrollments): that dragged every enrollment row ever made for every
            // batch into memory (and multiplied the joined rows) just to count the active ones.
            var query = _unitOfWork.Repository<Batch>().Query()
                .Include(b => b.Course)
                .Include(b => b.TeacherProfile).ThenInclude(t => t.User)
                .AsQueryable();
            if (status.HasValue)
            {
                query = query.Where(b => b.Status == status.Value);
            }

            var batches = await query.OrderBy(b => b.Name).ToListAsync(cancellationToken);
            var batchIds = batches.Select(b => b.Id).ToList();
            var activeCounts = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.Status == EnrollmentStatus.Active && batchIds.Contains(e.BatchId))
                .GroupBy(e => e.BatchId)
                .Select(g => new { BatchId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.BatchId, x => x.Count, cancellationToken);
            var completed = await CompletedSessionCountsAsync(batchIds, cancellationToken);
            return batches.Select(b =>
            {
                var dto = b.ToDto(activeCounts.GetValueOrDefault(b.Id));
                dto.CompletedSessions = completed.GetValueOrDefault(b.Id);
                return dto;
            }).ToList();
        }

        public async Task<BatchDto> GetAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var batch = await BaseQuery().FirstOrDefaultAsync(b => b.Id == id, cancellationToken)
                ?? throw new NotFoundException(nameof(Batch), id);

            return batch.ToDto(ActiveEnrollmentCount(batch));
        }

        /// <summary>A withdrawn student must free their seat — only Active rows count against capacity.</summary>
        private static int ActiveEnrollmentCount(Batch batch) =>
            batch.Enrollments.Count(e => e.Status == EnrollmentStatus.Active);

        public async Task<BatchDto> CreateAsync(SaveBatchRequest request, CancellationToken cancellationToken = default)
        {
            var course = await ValidateAsync(request, cancellationToken);

            var batch = new Batch
            {
                CourseId = request.CourseId,
                TeacherProfileId = request.TeacherProfileId,
                Name = request.Name.Trim(),
                // Individual courses always run one student per batch
                Capacity = course.Type == CourseType.Individual ? 1 : request.Capacity,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                DurationMinutesOverride = request.DurationMinutesOverride,
                PaymentPlanType = request.PaymentPlanType,
                PaymentAfterSessionsCount = request.PaymentAfterSessionsCount,
                PaymentDueDate = request.PaymentDueDate,
                OwnerName = CleanOwner(request.OwnerName),
                TeacherPayoutPerClass = request.TeacherPayoutPerClass,
                TeacherPayoutBasis = request.TeacherPayoutBasis,
                TimeZoneId = string.IsNullOrEmpty(request.TimeZoneId) ? null : request.TimeZoneId,
            };
            await _unitOfWork.Repository<Batch>().AddAsync(batch, cancellationToken);
            await _auditLog.StageAsync(AuditAction.Create, nameof(Batch), batch.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return await GetAsync(batch.Id, cancellationToken);
        }

        public async Task<BatchDto> UpdateAsync(Guid id, SaveBatchRequest request, CancellationToken cancellationToken = default)
        {
            var course = await ValidateAsync(request, cancellationToken);
            var batch = await _unitOfWork.Repository<Batch>().GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(Batch), id);

            var newCapacity = course.Type == CourseType.Individual ? 1 : request.Capacity;
            var activeCount = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .CountAsync(e => e.BatchId == id && e.Status == EnrollmentStatus.Active, cancellationToken);
            if (newCapacity < activeCount)
            {
                throw new DomainValidationException(
                    $"Batch '{batch.Name}' has {activeCount} active student(s); capacity can't be set below that " +
                    $"(withdraw students first). Switching an Individual course batch to Group (or back) is " +
                    $"blocked the same way once more than one student is enrolled.");
            }

            var previousTeacherProfileId = batch.TeacherProfileId;
            var teacherChanged = request.TeacherProfileId != previousTeacherProfileId;
            var previousDurationOverride = batch.DurationMinutesOverride;

            // Confirmed live: reassigning a batch's teacher here only ever updated the Batch row
            // itself — every ClassSession already generated for it (GenerateScheduleAsync sets
            // TeacherProfileId once, from the batch, at creation time and never revisits it) kept
            // pointing at whoever the teacher was when each session was created. The previous
            // teacher's own "My Classes" calendar kept showing every one of this batch's
            // not-yet-delivered sessions — under the batch's current (possibly since renamed)
            // name — because /api/sessions/mine filters on ClassSession.TeacherProfileId, not
            // Batch.TeacherProfileId. A real cross-account leak, not just a stale display: the
            // old teacher could still open and start a class that's no longer theirs.
            // Only sessions that haven't happened yet move — same scoping SetStatusAsync already
            // uses for its own dangling-sessions cleanup below — so a session someone already
            // taught keeps its original teacher for accurate attendance/payout history.
            // Validated (and the move applied to the tracked ClassSession rows) BEFORE any field
            // on `batch` itself is mutated below, so a blocked reassignment leaves this whole
            // update's tracked entities untouched rather than half-applied in memory.
            List<ClassSession> movingSessions = [];
            if (teacherChanged)
            {
                var now = DateTime.UtcNow;
                movingSessions = await _unitOfWork.Repository<ClassSession>().TrackedQuery()
                    .Where(s => s.BatchId == id
                        && (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                        && s.ScheduledStartAtUtc > now)
                    .ToListAsync(cancellationToken);

                if (movingSessions.Count > 0)
                {
                    // Don't silently double-book the incoming teacher — check their own calendar
                    // and approved leave against every slot this batch is about to hand them,
                    // the same two checks SessionService.EnsureTeacherIsFreeAsync runs for a single
                    // session, just against all of this batch's remaining slots at once. The
                    // candidate set (this one teacher's own other live sessions) is small, so the
                    // actual per-slot overlap check runs in memory rather than as a SQL join
                    // against an already-materialized list.
                    var moveWindowStart = movingSessions.Min(s => s.ScheduledStartAtUtc);
                    var moveWindowEnd = movingSessions.Max(s => s.ScheduledEndAtUtc);
                    var otherTeacherSessions = await _unitOfWork.Repository<ClassSession>().Query()
                        .Where(s => s.TeacherProfileId == request.TeacherProfileId
                            && s.BatchId != id
                            && (s.Status == SessionStatus.Scheduled
                                || s.Status == SessionStatus.InProgress
                                || s.Status == SessionStatus.CarriedForward)
                            && s.ScheduledStartAtUtc < moveWindowEnd
                            && s.ScheduledEndAtUtc > moveWindowStart)
                        .ToListAsync(cancellationToken);
                    var conflict = otherTeacherSessions
                        .Where(other => movingSessions.Any(moving =>
                            other.ScheduledStartAtUtc < moving.ScheduledEndAtUtc && other.ScheduledEndAtUtc > moving.ScheduledStartAtUtc))
                        .OrderBy(s => s.ScheduledStartAtUtc)
                        .FirstOrDefault();
                    if (conflict is not null)
                    {
                        throw new DomainValidationException(
                            $"Can't reassign this batch — the new teacher already has a session from " +
                            $"{DateTimeDisplay.ToLocal(conflict.ScheduledStartAtUtc)} to {DateTimeDisplay.ToLocal(conflict.ScheduledEndAtUtc)}.");
                    }

                    var onLeave = await _unitOfWork.Repository<LeaveRequest>().ExistsAsync(
                        l => l.TeacherProfileId == request.TeacherProfileId
                            && l.Status == LeaveStatus.Approved
                            && (l.IsClassWise
                                ? l.Sessions.Any(ls => ls.ClassSession.ScheduledStartAtUtc < moveWindowEnd
                                                       && ls.ClassSession.ScheduledEndAtUtc > moveWindowStart)
                                : l.StartAtUtc < moveWindowEnd && l.EndAtUtc > moveWindowStart),
                        cancellationToken);
                    if (onLeave)
                    {
                        throw new DomainValidationException("Can't reassign this batch — the new teacher has approved leave overlapping one or more of its remaining sessions.");
                    }
                }
            }

            // Same staleness bug as the teacher cascade above, for duration: GenerateScheduleAsync
            // bakes DurationMinutesOverride (or the course default) into each ClassSession's
            // ScheduledEndAtUtc once, at generation time, and refuses to run again once sessions
            // exist. Editing the batch's duration afterward — e.g. correcting a batch created
            // with the course's 45-minute default down to its real 35 minutes — used to only ever
            // update this Batch row; every already-generated session kept its original end time
            // forever, so the teacher's calendar (which computes duration from the real
            // start/end timestamps, not from the batch) kept showing the stale figure. Push the
            // new duration onto every still-undelivered session, same as the teacher move does.
            var effectivePreviousDuration = previousDurationOverride ?? course.DurationMinutes;
            var effectiveNewDuration = request.DurationMinutesOverride ?? course.DurationMinutes;
            var durationChanged = effectiveNewDuration != effectivePreviousDuration;

            // The teacher-reassignment query above already fetched exactly this session set
            // (same batch, same Scheduled/CarriedForward-and-still-future filter) — reuse it
            // instead of querying twice when both changed in the same request.
            List<ClassSession> durationSessions = teacherChanged ? movingSessions : [];
            if (durationChanged && !teacherChanged)
            {
                var durationNow = DateTime.UtcNow;
                durationSessions = await _unitOfWork.Repository<ClassSession>().TrackedQuery()
                    .Where(s => s.BatchId == id
                        && (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                        && s.ScheduledStartAtUtc > durationNow)
                    .ToListAsync(cancellationToken);
            }

            if (durationChanged && durationSessions.Count > 0)
            {
                // Extending duration can push a session into whatever the (possibly
                // just-reassigned) teacher already has booked right after it — same
                // double-booking guard as the teacher move, checked against the NEW end times
                // before anything is mutated.
                var finalTeacherId = request.TeacherProfileId;
                var moveWindowStart = durationSessions.Min(s => s.ScheduledStartAtUtc);
                var moveWindowEnd = durationSessions.Max(s => s.ScheduledStartAtUtc.AddMinutes(effectiveNewDuration));
                var otherTeacherSessions = await _unitOfWork.Repository<ClassSession>().Query()
                    .Where(s => s.TeacherProfileId == finalTeacherId
                        && s.BatchId != id
                        && (s.Status == SessionStatus.Scheduled
                            || s.Status == SessionStatus.InProgress
                            || s.Status == SessionStatus.CarriedForward)
                        && s.ScheduledStartAtUtc < moveWindowEnd
                        && s.ScheduledEndAtUtc > moveWindowStart)
                    .ToListAsync(cancellationToken);
                var durationConflict = otherTeacherSessions
                    .Where(other => durationSessions.Any(moving =>
                        other.ScheduledStartAtUtc < moving.ScheduledStartAtUtc.AddMinutes(effectiveNewDuration) && other.ScheduledEndAtUtc > moving.ScheduledStartAtUtc))
                    .OrderBy(s => s.ScheduledStartAtUtc)
                    .FirstOrDefault();
                if (durationConflict is not null)
                {
                    throw new DomainValidationException(
                        $"Can't change this batch's duration — extending it would overlap the teacher's session from " +
                        $"{DateTimeDisplay.ToLocal(durationConflict.ScheduledStartAtUtc)} to {DateTimeDisplay.ToLocal(durationConflict.ScheduledEndAtUtc)}.");
                }
            }

            // Re-arm the reminder whenever the plan itself changes — a corrected session count,
            // a pushed-out due date, or switching plan type entirely all mean whatever reminder
            // already fired (if any) was for a since-superseded plan.
            var paymentPlanChanged = batch.PaymentPlanType != request.PaymentPlanType
                || batch.PaymentAfterSessionsCount != request.PaymentAfterSessionsCount
                || batch.PaymentDueDate != request.PaymentDueDate;

            batch.CourseId = request.CourseId;
            batch.TeacherProfileId = request.TeacherProfileId;
            batch.Name = request.Name.Trim();
            batch.Capacity = newCapacity;
            batch.StartDate = request.StartDate;
            batch.EndDate = request.EndDate;
            batch.DurationMinutesOverride = request.DurationMinutesOverride;
            batch.PaymentPlanType = request.PaymentPlanType;
            batch.PaymentAfterSessionsCount = request.PaymentAfterSessionsCount;
            batch.PaymentDueDate = request.PaymentDueDate;
            batch.OwnerName = CleanOwner(request.OwnerName);
            batch.TeacherPayoutPerClass = request.TeacherPayoutPerClass;
            batch.TeacherPayoutBasis = request.TeacherPayoutBasis;
            batch.TimeZoneId = string.IsNullOrEmpty(request.TimeZoneId) ? null : request.TimeZoneId;
            if (paymentPlanChanged)
            {
                batch.PaymentReminderSentAtUtc = null;
                batch.PaymentAlertSessionCount = null;
            }

            if (movingSessions.Count > 0)
            {
                foreach (var session in movingSessions)
                {
                    session.AssignTeacher(request.TeacherProfileId);
                }
                await _auditLog.StageAsync(AuditAction.Update, nameof(ClassSession),
                    changesJson: $"{{\"batchId\":\"{batch.Id}\",\"teacherReassigned\":true,\"from\":\"{previousTeacherProfileId}\",\"to\":\"{request.TeacherProfileId}\",\"sessionCount\":{movingSessions.Count}}}",
                    cancellationToken: cancellationToken);
            }

            if (durationChanged && durationSessions.Count > 0)
            {
                foreach (var session in durationSessions)
                {
                    session.ScheduledEndAtUtc = session.ScheduledStartAtUtc.AddMinutes(effectiveNewDuration);
                }
                await _auditLog.StageAsync(AuditAction.Update, nameof(ClassSession),
                    changesJson: $"{{\"batchId\":\"{batch.Id}\",\"durationReconciled\":true,\"from\":{effectivePreviousDuration},\"to\":{effectiveNewDuration},\"sessionCount\":{durationSessions.Count}}}",
                    cancellationToken: cancellationToken);
            }

            await _auditLog.StageAsync(AuditAction.Update, nameof(Batch), batch.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return await GetAsync(batch.Id, cancellationToken);
        }

        public async Task<BatchDto> SetStatusAsync(Guid id, BatchStatus status, Guid? actorUserId = null, CancellationToken cancellationToken = default)
        {
            var batch = await _unitOfWork.Repository<Batch>().GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(Batch), id);

            batch.Status = status;
            if (status == BatchStatus.Dormant && batch.CompletedAtUtc is null)
            {
                // Marks when this batch stopped running — informational only; each
                // SessionRecording carries its own independent 15-day ExpiresAtUtc set at
                // upload time (SessionService.AddRecordingAsync), so this field doesn't gate it.
                batch.CompletedAtUtc = DateTime.UtcNow;
            }

            // A batch that's Dormant/Archived isn't running classes anymore — a still-Scheduled
            // future session left on the calendar would keep blocking the teacher's other slots
            // and go out via reminders for a batch nobody's tracking. The natural
            // course-completion path (MoveBatchToDormantIfCourseCompletedAsync) never has any
            // future sessions left to cancel; this only bites the manual/early transition.
            if (status is BatchStatus.Dormant or BatchStatus.Archived)
            {
                var who = await CancelledBy.DescribeAsync(_unitOfWork, actorUserId, cancellationToken);
                await CancelDanglingFutureSessionsAsync(id, CancelledBy.Reason(who, null), cancellationToken);
                await ExpireSubscriptionsForCompletedBatchAsync(batch, cancellationToken);
            }

            await _auditLog.StageAsync(AuditAction.Update, nameof(Batch), batch.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return await GetAsync(batch.Id, cancellationToken);
        }

        /// <summary>
        /// Soft-deletes the batch (BaseEntity.IsDeleted — the global query filter in
        /// AceDbContext.OnModelCreating then excludes it from every future query). Refused
        /// while it still has an active student: unlike Archive, which just changes Status and
        /// leaves the batch fully visible, a deleted batch disappears from every list, and that
        /// student would be left enrolled in a batch nobody can see or manage anymore — withdraw
        /// them (or move them to another batch) first. Any still-undelivered session left over
        /// (e.g. a batch whose last student was withdrawn without RemoveStudentAsync cancelling
        /// their future sessions) is cancelled the same way SetStatusAsync does for
        /// Dormant/Archived, so nothing stays on a teacher's or parent's calendar for a batch
        /// that no longer exists.
        /// </summary>
        public async Task DeleteAsync(Guid id, Guid? actorUserId = null, CancellationToken cancellationToken = default)
        {
            var batch = await _unitOfWork.Repository<Batch>().GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(Batch), id);

            var activeCount = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .CountAsync(e => e.BatchId == id && e.Status == EnrollmentStatus.Active, cancellationToken);
            if (activeCount > 0)
            {
                throw new DomainValidationException(
                    $"Batch '{batch.Name}' has {activeCount} active student(s); withdraw them (or move them to another batch) before deleting it.");
            }

            // Just "Cancelled by {name} ({role})": the session list used to show these classes as
            // "Batch deleted." with no name, which the client asked never to show users.
            var who = await CancelledBy.DescribeAsync(_unitOfWork, actorUserId, cancellationToken);
            var cancelledSessionCount = await CancelDanglingFutureSessionsAsync(id, CancelledBy.Reason(who, null), cancellationToken);

            _unitOfWork.Repository<Batch>().Remove(batch);
            // Who deleted it and when are already captured without any extra work here — this
            // row's own UpdatedBy/DeletedAtUtc (AuditableEntityInterceptor, on every AuditEntity)
            // and this AuditLog row's own ActorUserId/CreatedAtUtc (AuditLogService.StageAsync)
            // both record it. changesJson adds the one thing neither of those captures on its
            // own: what this batch was actually staffed with and how many sessions the deletion
            // just cancelled, for anyone reviewing the trail later.
            await _auditLog.StageAsync(AuditAction.Delete, nameof(Batch), batch.Id.ToString(),
                changesJson: $"{{\"teacherProfileId\":\"{batch.TeacherProfileId}\",\"cancelledSessionCount\":{cancelledSessionCount}}}",
                cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Cancels every still-undelivered (Scheduled/CarriedForward, not yet started) session
        /// for a batch that's stopped running — shared by SetStatusAsync's Dormant/Archived
        /// transition and DeleteAsync, so neither leaves a session dangling on a calendar for a
        /// batch nobody's tracking anymore. Returns how many were cancelled.
        /// </summary>
        public async Task<int> CancelUpcomingSessionsAsync(Guid id, Guid? cancelledByUserId, CancellationToken cancellationToken = default)
        {
            // Client: rather than deleting a batch (and its history) to change its schedule, clear
            // all upcoming classes at once and generate new ones.
            var exists = await _unitOfWork.Repository<Batch>().ExistsAsync(b => b.Id == id, cancellationToken);
            if (!exists)
            {
                throw new NotFoundException(nameof(Batch), id);
            }

            var who = await CancelledBy.DescribeAsync(_unitOfWork, cancelledByUserId, cancellationToken);
            var count = await CancelDanglingFutureSessionsAsync(
                id, CancelledBy.Reason(who, $"all upcoming classes of the batch {SessionVisibility.ScheduleRebuiltMarker}"), cancellationToken);
            await _auditLog.StageAsync(AuditAction.Update, nameof(Batch), id.ToString(),
                changesJson: $"{{\"upcomingSessionsCancelled\":{count}}}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return count;
        }

        private async Task<int> CancelDanglingFutureSessionsAsync(Guid batchId, string cancellationReason, CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            var danglingSessions = await _unitOfWork.Repository<ClassSession>().TrackedQuery()
                .Where(s => s.BatchId == batchId
                    && (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                    && s.ScheduledStartAtUtc > now)
                .ToListAsync(cancellationToken);

            foreach (var session in danglingSessions)
            {
                session.Status = SessionStatus.Cancelled;
                session.CancellationReason = cancellationReason;
            }

            return danglingSessions.Count;
        }

        public async Task<ReconcileStaleSessionTeachersResultDto> ReconcileStaleSessionTeachersAsync(
            CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;

            // The cascade in UpdateAsync only started running once that fix shipped — anything
            // reassigned before then still has ClassSession rows stamped with whoever the
            // teacher was at generation time, even though the Batch row itself has long since
            // moved on. Find every such orphaned, still-undelivered session in one query.
            var staleSessions = await _unitOfWork.Repository<ClassSession>().TrackedQuery()
                .Include(s => s.Batch)
                .Where(s => (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                    && s.ScheduledStartAtUtc > now
                    && s.Batch != null
                    && s.TeacherProfileId != s.Batch.TeacherProfileId)
                .ToListAsync(cancellationToken);

            var conflicts = new List<ReconcileStaleSessionTeacherConflictDto>();
            var sessionsMoved = 0;
            var batchesFixed = 0;

            foreach (var group in staleSessions.GroupBy(s => s.BatchId))
            {
                var movingSessions = group.ToList();
                var batch = movingSessions[0].Batch!;
                var newTeacherId = batch.TeacherProfileId;

                // Same double-booking + approved-leave guard UpdateAsync's own reassignment
                // cascade runs, so this repair can't silently hand the new teacher a conflicting
                // slot just because the corruption predates them.
                var moveWindowStart = movingSessions.Min(s => s.ScheduledStartAtUtc);
                var moveWindowEnd = movingSessions.Max(s => s.ScheduledEndAtUtc);
                var otherTeacherSessions = await _unitOfWork.Repository<ClassSession>().Query()
                    .Where(s => s.TeacherProfileId == newTeacherId
                        && s.BatchId != batch.Id
                        && (s.Status == SessionStatus.Scheduled
                            || s.Status == SessionStatus.InProgress
                            || s.Status == SessionStatus.CarriedForward)
                        && s.ScheduledStartAtUtc < moveWindowEnd
                        && s.ScheduledEndAtUtc > moveWindowStart)
                    .ToListAsync(cancellationToken);
                var conflict = otherTeacherSessions
                    .Where(other => movingSessions.Any(moving =>
                        other.ScheduledStartAtUtc < moving.ScheduledEndAtUtc && other.ScheduledEndAtUtc > moving.ScheduledStartAtUtc))
                    .OrderBy(s => s.ScheduledStartAtUtc)
                    .FirstOrDefault();
                if (conflict is not null)
                {
                    conflicts.Add(new ReconcileStaleSessionTeacherConflictDto(batch.Id, batch.Name, newTeacherId,
                        $"New teacher already has a session from {DateTimeDisplay.ToLocal(conflict.ScheduledStartAtUtc)} to {DateTimeDisplay.ToLocal(conflict.ScheduledEndAtUtc)}."));
                    continue;
                }

                var onLeave = await _unitOfWork.Repository<LeaveRequest>().ExistsAsync(
                    l => l.TeacherProfileId == newTeacherId
                        && l.Status == LeaveStatus.Approved
                        && (l.IsClassWise
                            ? l.Sessions.Any(ls => ls.ClassSession.ScheduledStartAtUtc < moveWindowEnd
                                                   && ls.ClassSession.ScheduledEndAtUtc > moveWindowStart)
                            : l.StartAtUtc < moveWindowEnd && l.EndAtUtc > moveWindowStart),
                    cancellationToken);
                if (onLeave)
                {
                    conflicts.Add(new ReconcileStaleSessionTeacherConflictDto(batch.Id, batch.Name, newTeacherId,
                        "New teacher has approved leave overlapping one or more of this batch's remaining sessions."));
                    continue;
                }

                var movedFrom = movingSessions.Select(s => s.TeacherProfileId).Distinct().ToList();
                foreach (var session in movingSessions)
                {
                    session.AssignTeacher(newTeacherId);
                }
                await _auditLog.StageAsync(AuditAction.Update, nameof(ClassSession),
                    changesJson: $"{{\"batchId\":\"{batch.Id}\",\"staleTeacherReconciled\":true,\"from\":[{string.Join(",", movedFrom.Select(t => $"\"{t}\""))}],\"to\":\"{newTeacherId}\",\"sessionCount\":{movingSessions.Count}}}",
                    cancellationToken: cancellationToken);

                batchesFixed++;
                sessionsMoved += movingSessions.Count;
            }

            if (sessionsMoved > 0)
            {
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            return new ReconcileStaleSessionTeachersResultDto(batchesFixed, sessionsMoved, conflicts);
        }

        public async Task<ReconcileStaleSessionDurationsResultDto> ReconcileStaleSessionDurationsAsync(
            CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;

            // Same shape of staleness as ReconcileStaleSessionTeachersAsync, for duration: a
            // batch whose DurationMinutesOverride was edited (or whose course's DurationMinutes
            // it fell back to has changed) after its schedule was generated left every
            // already-generated, still-undelivered ClassSession stamped with the old end time —
            // UpdateAsync's cascade only applies to edits made after that fix shipped. Compare
            // each session's real (start, end) gap against what the batch says it should be
            // today and collect anything that no longer matches.
            var candidateSessions = await _unitOfWork.Repository<ClassSession>().TrackedQuery()
                .Include(s => s.Batch).ThenInclude(b => b!.Course)
                .Where(s => (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                    && s.ScheduledStartAtUtc > now
                    && s.Batch != null)
                .ToListAsync(cancellationToken);

            var staleSessions = candidateSessions
                .Where(s => s.ScheduledEndAtUtc != s.ScheduledStartAtUtc.AddMinutes(
                    s.Batch!.DurationMinutesOverride ?? s.Batch.Course.DurationMinutes))
                .ToList();

            var conflicts = new List<ReconcileStaleSessionDurationConflictDto>();
            var sessionsFixed = 0;
            var batchesFixed = 0;

            foreach (var group in staleSessions.GroupBy(s => s.BatchId))
            {
                var sessions = group.ToList();
                var batch = sessions[0].Batch!;
                var effectiveDuration = batch.DurationMinutesOverride ?? batch.Course.DurationMinutes;

                // Same double-booking guard as the teacher-move repair: don't silently push a
                // session into whatever this batch's teacher already has booked right after it
                // just because the corruption predates this fix.
                var moveWindowStart = sessions.Min(s => s.ScheduledStartAtUtc);
                var moveWindowEnd = sessions.Max(s => s.ScheduledStartAtUtc.AddMinutes(effectiveDuration));
                var otherTeacherSessions = await _unitOfWork.Repository<ClassSession>().Query()
                    .Where(s => s.TeacherProfileId == batch.TeacherProfileId
                        && s.BatchId != batch.Id
                        && (s.Status == SessionStatus.Scheduled
                            || s.Status == SessionStatus.InProgress
                            || s.Status == SessionStatus.CarriedForward)
                        && s.ScheduledStartAtUtc < moveWindowEnd
                        && s.ScheduledEndAtUtc > moveWindowStart)
                    .ToListAsync(cancellationToken);
                var conflict = otherTeacherSessions
                    .Where(other => sessions.Any(moving =>
                        other.ScheduledStartAtUtc < moving.ScheduledStartAtUtc.AddMinutes(effectiveDuration) && other.ScheduledEndAtUtc > moving.ScheduledStartAtUtc))
                    .OrderBy(s => s.ScheduledStartAtUtc)
                    .FirstOrDefault();
                if (conflict is not null)
                {
                    conflicts.Add(new ReconcileStaleSessionDurationConflictDto(batch.Id, batch.Name, effectiveDuration,
                        $"Correcting the duration would overlap the teacher's session from {DateTimeDisplay.ToLocal(conflict.ScheduledStartAtUtc)} to {DateTimeDisplay.ToLocal(conflict.ScheduledEndAtUtc)}."));
                    continue;
                }

                foreach (var session in sessions)
                {
                    session.ScheduledEndAtUtc = session.ScheduledStartAtUtc.AddMinutes(effectiveDuration);
                }
                await _auditLog.StageAsync(AuditAction.Update, nameof(ClassSession),
                    changesJson: $"{{\"batchId\":\"{batch.Id}\",\"staleDurationReconciled\":true,\"to\":{effectiveDuration},\"sessionCount\":{sessions.Count}}}",
                    cancellationToken: cancellationToken);

                batchesFixed++;
                sessionsFixed += sessions.Count;
            }

            if (sessionsFixed > 0)
            {
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            return new ReconcileStaleSessionDurationsResultDto(batchesFixed, sessionsFixed, conflicts);
        }

        /// <summary>
        /// A Subscription has no direct link to a Batch — only ChildId + PackagePlanId — so
        /// there's no FK this could join on directly. Instead: find the children who were
        /// actively enrolled in this (now finished) batch, then find their Active subscriptions
        /// whose plan is for the SAME course this batch just ran. Those subscriptions were
        /// paying for a course that has now finished, so leaving them Active would let
        /// BillingBackgroundService keep invoicing for it indefinitely.
        /// Edge case accepted: a child enrolled in two concurrent batches of the same course
        /// would have that subscription expired when either batch finishes first.
        /// </summary>
        private async Task ExpireSubscriptionsForCompletedBatchAsync(Batch batch, CancellationToken cancellationToken)
        {
            var childIds = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.BatchId == batch.Id && e.Status == EnrollmentStatus.Active)
                .Select(e => e.ChildId)
                .ToListAsync(cancellationToken);
            if (childIds.Count == 0)
            {
                return;
            }

            var subscriptions = await _unitOfWork.Repository<Subscription>().TrackedQuery()
                .Where(s => childIds.Contains(s.ChildId)
                    && s.Status == SubscriptionStatus.Active
                    && s.PackagePlan.CourseId == batch.CourseId)
                .ToListAsync(cancellationToken);

            foreach (var subscription in subscriptions)
            {
                subscription.Status = SubscriptionStatus.Expired;
                subscription.NextBillingAtUtc = null;
            }
        }

        public async Task<IReadOnlyList<BatchStudentDto>> ListEnrollmentsAsync(Guid batchId, CancellationToken cancellationToken = default)
        {
            var enrollments = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.BatchId == batchId && e.Status == EnrollmentStatus.Active)
                .Include(e => e.Child).ThenInclude(c => c.StudentProfile).ThenInclude(p => p.User)
                .OrderBy(e => e.Child.FirstName).ThenBy(e => e.Child.LastName)
                .ToListAsync(cancellationToken);

            return enrollments.Select(e => e.ToDto()).ToList();
        }

        /// <summary>Teacher's own "My Students" page — see TeacherStudentDto's own doc comment
        /// for the feedback this answers. One row per active enrollment across every batch
        /// this teacher is assigned to, with per-batch progress and per-child attendance
        /// computed via grouped queries rather than one lookup per child (the exact N+1 shape
        /// already found and fixed elsewhere this session).</summary>
        public async Task<IReadOnlyList<TeacherStudentDto>> ListMyStudentsAsync(Guid teacherUserId, CancellationToken cancellationToken = default)
        {
            var teacherProfileId = await _unitOfWork.Repository<TeacherProfile>().Query()
                .Where(t => t.UserId == teacherUserId)
                .Select(t => (Guid?)t.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (teacherProfileId is null)
            {
                return [];
            }

            var enrollments = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.Status == EnrollmentStatus.Active
                    && e.Batch.TeacherProfileId == teacherProfileId
                    && !e.Batch.IsDeleted)
                .Include(e => e.Child).ThenInclude(c => c.StudentProfile).ThenInclude(p => p.User)
                .Include(e => e.Batch).ThenInclude(b => b.Course)
                .OrderBy(e => e.Child.FirstName).ThenBy(e => e.Child.LastName)
                .ToListAsync(cancellationToken);

            if (enrollments.Count == 0)
            {
                return [];
            }

            var batchIds = enrollments.Select(e => e.BatchId).Distinct().ToList();

            // Course-progress side: every completed session's own start time, per batch --
            // needed as the real "how many classes actually ran" denominator below, not just a
            // count, since a child who enrolled partway through must only be judged against
            // sessions that ran after they joined. Every child in the same batch shares this
            // list, so it's one grouped query instead of one per enrollment.
            var completedSessionsByBatch = await _unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.BatchId.HasValue && batchIds.Contains(s.BatchId.Value) && s.Status == SessionStatus.Completed)
                .Select(s => new { BatchId = s.BatchId!.Value, s.ScheduledStartAtUtc })
                .ToListAsync(cancellationToken);
            var completedByBatch = completedSessionsByBatch
                .GroupBy(s => s.BatchId)
                .ToDictionary(g => g.Key, g => g.Select(s => s.ScheduledStartAtUtc).ToList());

            // Attendance side: Present rows only, per (child, batch) pair -- a child who never
            // joined and was never manually marked Absent has NO row at all (auto-capture only
            // ever writes Present; Absent is a manual teacher entry — see
            // AcademicOpsService.CaptureAttendanceCoreAsync), so the "how many classes ran"
            // denominator above must come from actual completed sessions, never from counting
            // attendance rows -- that would silently undercount a chronically absent child down
            // to "no sessions yet" instead of flagging them, the exact opposite of what this
            // page exists for.
            var childIds = enrollments.Select(e => e.ChildId).Distinct().ToList();
            var presentRows = await _unitOfWork.Repository<SessionAttendance>().Query()
                .Where(a => a.ParticipantType == ParticipantType.Student
                    && a.Status == AttendanceStatus.Present
                    && a.ChildId.HasValue && childIds.Contains(a.ChildId.Value)
                    && a.ClassSession.BatchId.HasValue && batchIds.Contains(a.ClassSession.BatchId.Value))
                .Select(a => new
                {
                    a.ChildId,
                    BatchId = a.ClassSession.BatchId!.Value,
                    a.ClassSession.ScheduledStartAtUtc,
                    a.JoinedAtUtc,
                })
                .ToListAsync(cancellationToken);

            return enrollments.Select(e =>
            {
                var completedDates = completedByBatch.GetValueOrDefault(e.BatchId, []);
                var completed = completedDates.Count;
                var totalSessions = e.Batch.Course.TotalSessions;
                var sinceEnrollment = completedDates.Count(d => d >= e.CreatedAtUtc);
                var present = presentRows.Where(a => a.ChildId == e.ChildId && a.BatchId == e.BatchId && a.ScheduledStartAtUtc >= e.CreatedAtUtc).ToList();

                return new TeacherStudentDto
                {
                    ChildId = e.ChildId,
                    ChildName = $"{e.Child.FirstName} {e.Child.LastName}".Trim(),
                    ParentName = $"{e.Child.StudentProfile.User.FirstName} {e.Child.StudentProfile.User.LastName}".Trim(),
                    AcademicLevel = e.Child.AcademicLevel,
                    BatchId = e.BatchId,
                    BatchName = e.Batch.Name,
                    CourseName = e.Batch.Course.Name,
                    EnrolledAtUtc = e.CreatedAtUtc,
                    TotalSessions = totalSessions,
                    CompletedSessions = completed,
                    RemainingSessions = Math.Max(0, totalSessions - completed),
                    SessionsSinceEnrollment = sinceEnrollment,
                    AttendedCount = present.Count,
                    LastAttendedAtUtc = present.Count > 0 ? present.Max(a => a.JoinedAtUtc) : null,
                };
            }).ToList();
        }

        public async Task<IReadOnlyList<UnassignedChildDto>> ListUnassignedStudentsAsync(Guid batchId, CancellationToken cancellationToken = default)
        {
            var alreadyEnrolledChildIds = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.BatchId == batchId && e.Status == EnrollmentStatus.Active)
                .Select(e => e.ChildId)
                .ToListAsync(cancellationToken);

            var candidates = await _unitOfWork.Repository<Child>().Query()
                .Where(c => c.IsActive && !alreadyEnrolledChildIds.Contains(c.Id))
                .Include(c => c.StudentProfile).ThenInclude(p => p.User)
                .OrderBy(c => c.FirstName).ThenBy(c => c.LastName)
                .ToListAsync(cancellationToken);

            // Course(s) each candidate is already enrolled in elsewhere -- the client-reported
            // "can't tell which profile belongs to which course" case: a same-named child can
            // legitimately have two Child rows (one per course they're enrolled in), and this is
            // the only signal the picker has to tell them apart besides parent name/email.
            var candidateIds = candidates.Select(c => c.Id).ToList();
            var coursesByChild = (await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .Where(e => candidateIds.Contains(e.ChildId) && e.Status == EnrollmentStatus.Active)
                    .Select(e => new { e.ChildId, CourseName = e.Batch.Course.Name })
                    .ToListAsync(cancellationToken))
                .GroupBy(e => e.ChildId)
                .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(x => x.CourseName).Distinct()));

            return candidates.Select(c => new UnassignedChildDto
            {
                ChildId = c.Id,
                ChildName = $"{c.FirstName} {c.LastName}".Trim(),
                ParentName = c.StudentProfile?.User is { } u ? $"{u.FirstName} {u.LastName}".Trim() : "—",
                ParentEmail = c.StudentProfile?.User?.Email,
                AcademicLevel = c.AcademicLevel,
                CurrentCourses = coursesByChild.TryGetValue(c.Id, out var names) && names.Length > 0 ? names : null,
            }).ToList();
        }

        public async Task<BatchStudentDto> AssignStudentAsync(Guid batchId, Guid childId, CancellationToken cancellationToken = default)
        {
            // The capacity check (count active enrollments, compare to batch.Capacity) and the
            // enrollment insert below are a check-then-act pair with nothing atomic binding them
            // together — two admins/coordinators assigning two DIFFERENT children to the same
            // near-full batch within the same window can both read the same activeCount under
            // capacity, both pass the check, and both insert (the only unique index is
            // (BatchId, ChildId), which guards the same child twice, not the batch's headcount).
            // A 10-seat batch could silently fill to 11. SERIALIZABLE — with every read fresh
            // inside, not values fetched before this block started — makes Postgres abort one of
            // two truly concurrent attempts instead of letting both squeeze through.
            var (batch, child, enrollment) = await _unitOfWork.ExecuteInSerializableTransactionAsync(async ct =>
            {
                // Load tracked (Repository.Query() is AsNoTracking) — no Include, so nothing here
                // pulls the Enrollments navigation into the tracker just to mutate one row of it.
                var b = await _unitOfWork.Repository<Batch>().FirstOrDefaultAsync(x => x.Id == batchId, ct)
                    ?? throw new NotFoundException(nameof(Batch), batchId);

                if (b.Status != BatchStatus.Active)
                {
                    throw new DomainValidationException($"Batch '{b.Name}' is {b.Status} and cannot take new enrollments.");
                }

                var c = await _unitOfWork.Repository<Child>().Query()
                    .Include(x => x.StudentProfile).ThenInclude(p => p.User)
                    .FirstOrDefaultAsync(x => x.Id == childId, ct)
                    ?? throw new NotFoundException(nameof(Child), childId);

                // Tracked lookup for this exact pair — the only row we might mutate below. Loading
                // it via the Batch.Enrollments navigation instead would return a second, detached
                // copy whenever the row is already tracked elsewhere in this DbContext, and
                // Update()-ing that copy throws ("already tracked with the same key").
                var existing = await _unitOfWork.Repository<BatchEnrollment>()
                    .FirstOrDefaultAsync(x => x.BatchId == batchId && x.ChildId == childId, ct);
                if (existing?.Status == EnrollmentStatus.Active)
                {
                    throw new ConflictException($"{c.FirstName} is already enrolled in this batch.");
                }

                var activeCount = await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .CountAsync(x => x.BatchId == batchId && x.Status == EnrollmentStatus.Active, ct);
                if (activeCount >= b.Capacity)
                {
                    throw new DomainValidationException(
                        $"Batch '{b.Name}' is at capacity ({b.Capacity}/{b.Capacity}). Increase capacity or choose another batch.");
                }

                BatchEnrollment e;
                if (existing is not null)
                {
                    // A unique (BatchId, ChildId) index means a previously withdrawn student is
                    // re-activated in place, never re-inserted.
                    existing.Status = EnrollmentStatus.Active;
                    _unitOfWork.Repository<BatchEnrollment>().Update(existing);
                    e = existing;
                }
                else
                {
                    e = new BatchEnrollment { BatchId = batchId, ChildId = childId, Status = EnrollmentStatus.Active };
                    await _unitOfWork.Repository<BatchEnrollment>().AddAsync(e, ct);
                }

                // AuditLog.EntityId is MaxLength(64) — a single Guid fits, "batchId:childId" (73
                // chars) doesn't. The enrollment's own id is enough to look the row up.
                await _auditLog.StageAsync(AuditAction.Create, nameof(BatchEnrollment), e.Id.ToString(), cancellationToken: ct);
                await _unitOfWork.SaveChangesAsync(ct);
                return (b, c, e);
            }, cancellationToken);

            // Outside the transaction: a retried attempt must not re-send this email.
            var studentUser = child.StudentProfile?.User;
            if (studentUser is not null)
            {
                await _notificationService.SendTemplatedEmailAsync(
                    studentUser.Id, studentUser.Email, NotificationType.General,
                    "batch-assignment",
                    new Dictionary<string, string>
                    {
                        ["ChildFirstName"] = child.FirstName,
                        ["ChildFullName"] = $"{child.FirstName} {child.LastName}".Trim(),
                        ["BatchName"] = batch.Name,
                    },
                    cancellationToken);
            }

            // Build the DTO directly rather than assigning enrollment.Child = child: child
            // came from a no-tracking query, and pointing a TRACKED entity's navigation at a
            // detached instance makes EF try to attach that whole graph on the next
            // SaveChanges — corrupting the tracker if this Child is already tracked elsewhere
            // in the same DbContext (e.g. this same request/scope).
            return new BatchStudentDto
            {
                EnrollmentId = enrollment.Id,
                ChildId = child.Id,
                ChildName = $"{child.FirstName} {child.LastName}".Trim(),
                AcademicLevel = child.AcademicLevel,
                Status = enrollment.Status,
                EnrolledAtUtc = enrollment.CreatedAtUtc,
            };
        }

        public async Task<BatchTransferDto> TransferStudentAsync(
            TransferStudentRequest request, Guid? actorUserId = null, CancellationToken cancellationToken = default)
        {
            var reason = request.Reason?.Trim();
            if (string.IsNullOrEmpty(reason))
            {
                throw new DomainValidationException("Give a reason for the transfer.");
            }

            if (request.FromBatchId == request.ToBatchId)
            {
                throw new DomainValidationException("Pick a different batch to move to.");
            }

            var childId = request.ChildId;
            var who = await CancelledBy.DescribeAsync(_unitOfWork, actorUserId, cancellationToken);

            // Serializable for the same reason as AssignStudentAsync: the capacity check and the
            // insert must not be separable, and both halves of the move succeed or neither does.
            var (from, to, child, transfer, cancelled) = await _unitOfWork.ExecuteInSerializableTransactionAsync(async ct =>
            {
                var source = await _unitOfWork.Repository<Batch>().FirstOrDefaultAsync(x => x.Id == request.FromBatchId, ct)
                    ?? throw new NotFoundException(nameof(Batch), request.FromBatchId);
                var target = await _unitOfWork.Repository<Batch>().FirstOrDefaultAsync(x => x.Id == request.ToBatchId, ct)
                    ?? throw new NotFoundException(nameof(Batch), request.ToBatchId);
                if (target.Status != BatchStatus.Active)
                {
                    throw new DomainValidationException($"Batch '{target.Name}' is {target.Status} and cannot take new enrollments.");
                }

                var c = await _unitOfWork.Repository<Child>().Query()
                    .Include(x => x.StudentProfile).ThenInclude(p => p.User)
                    .FirstOrDefaultAsync(x => x.Id == childId, ct)
                    ?? throw new NotFoundException(nameof(Child), childId);
                if (!c.IsActive)
                {
                    throw new DomainValidationException($"{c.FirstName} is not an active student (marked as left or passed out).");
                }

                var current = await _unitOfWork.Repository<BatchEnrollment>().FirstOrDefaultAsync(
                    x => x.BatchId == source.Id && x.ChildId == childId && x.Status == EnrollmentStatus.Active, ct)
                    ?? throw new NotFoundException("No active enrollment matches this batch and child.");

                var existing = await _unitOfWork.Repository<BatchEnrollment>()
                    .FirstOrDefaultAsync(x => x.BatchId == target.Id && x.ChildId == childId, ct);
                if (existing?.Status == EnrollmentStatus.Active)
                {
                    throw new ConflictException($"{c.FirstName} is already enrolled in '{target.Name}'.");
                }

                var activeCount = await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .CountAsync(x => x.BatchId == target.Id && x.Status == EnrollmentStatus.Active, ct);
                if (activeCount >= target.Capacity)
                {
                    throw new DomainValidationException(
                        $"Batch '{target.Name}' is at capacity ({target.Capacity}/{target.Capacity}). Increase capacity or choose another batch.");
                }

                current.Status = EnrollmentStatus.Withdrawn;
                _unitOfWork.Repository<BatchEnrollment>().Update(current);

                if (existing is not null)
                {
                    existing.Status = EnrollmentStatus.Active;
                    // Coming back to a batch: classes held while the child was elsewhere aren't theirs.
                    existing.CreatedAtUtc = DateTime.UtcNow;
                    _unitOfWork.Repository<BatchEnrollment>().Update(existing);
                }
                else
                {
                    await _unitOfWork.Repository<BatchEnrollment>().AddAsync(
                        new BatchEnrollment { BatchId = target.Id, ChildId = childId, Status = EnrollmentStatus.Active }, ct);
                }

                var record = new BatchTransfer
                {
                    ChildId = childId,
                    FromBatchId = source.Id,
                    FromBatchName = source.Name,
                    ToBatchId = target.Id,
                    ToBatchName = target.Name,
                    Reason = reason,
                };
                await _unitOfWork.Repository<BatchTransfer>().AddAsync(record, ct);

                var sessionsCancelled = 0;
                if (request.CancelSourceSessionsIfEmpty
                    && !await _unitOfWork.Repository<BatchEnrollment>().ExistsAsync(
                        x => x.BatchId == source.Id && x.ChildId != childId && x.Status == EnrollmentStatus.Active, ct))
                {
                    sessionsCancelled = await CancelDanglingFutureSessionsAsync(
                        source.Id, CancelledBy.Reason(who, "the only student moved to another batch"), ct);
                }

                await _auditLog.StageAsync(AuditAction.Update, nameof(BatchEnrollment), current.Id.ToString(),
                    changesJson: $"{{\"transferredTo\":\"{target.Id}\",\"cancelledSessionCount\":{sessionsCancelled}}}",
                    cancellationToken: ct);
                await _unitOfWork.SaveChangesAsync(ct);
                return (source, target, c, record, sessionsCancelled);
            }, cancellationToken);

            var warnings = await TransferWarningsAsync(from, to, childId, cancellationToken);
            if (cancelled > 0)
            {
                warnings.Add($"{cancelled} upcoming class(es) of '{from.Name}' were cancelled because it has no students left.");
            }

            // Outside the transaction: a retried attempt must not re-send this email.
            var studentUser = child.StudentProfile?.User;
            if (studentUser is not null)
            {
                await _notificationService.SendTemplatedEmailAsync(
                    studentUser.Id, studentUser.Email, NotificationType.General,
                    "batch-assignment",
                    new Dictionary<string, string>
                    {
                        ["ChildFirstName"] = child.FirstName,
                        ["ChildFullName"] = $"{child.FirstName} {child.LastName}".Trim(),
                        ["BatchName"] = to.Name,
                    },
                    cancellationToken);
            }

            return new BatchTransferDto
            {
                Id = transfer.Id,
                ChildId = child.Id,
                ChildName = $"{child.FirstName} {child.LastName}".Trim(),
                FromBatchId = from.Id,
                FromBatchName = from.Name,
                ToBatchId = to.Id,
                ToBatchName = to.Name,
                Reason = transfer.Reason,
                TransferredAtUtc = transfer.CreatedAtUtc,
                Warnings = warnings,
            };
        }

        /// <summary>What a transfer deliberately leaves alone (money, timetables) but staff should check.</summary>
        private async Task<List<string>> TransferWarningsAsync(Batch from, Batch to, Guid childId, CancellationToken cancellationToken)
        {
            var warnings = new List<string>();
            var now = DateTime.UtcNow;

            if (from.CourseId != to.CourseId)
            {
                var plans = await _unitOfWork.Repository<Subscription>().Query()
                    .Where(s => s.ChildId == childId && s.Status == SubscriptionStatus.Active && s.PackagePlan.CourseId == from.CourseId)
                    .Select(s => s.PackagePlan.Name)
                    .ToListAsync(cancellationToken);
                if (plans.Count > 0)
                {
                    warnings.Add($"Fees were not changed: the plan(s) {string.Join(", ", plans)} for the old course are still active. Review them in Billing.");
                }
                else
                {
                    warnings.Add("The new batch is a different course. No fees or invoices were changed; review them in Billing.");
                }
            }

            var upcoming = await _unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.BatchId == to.Id
                    && (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                    && s.ScheduledStartAtUtc > now)
                .Select(s => new { s.ScheduledStartAtUtc, s.ScheduledEndAtUtc })
                .ToListAsync(cancellationToken);
            if (upcoming.Count == 0)
            {
                warnings.Add($"'{to.Name}' has no upcoming classes yet. Generate its schedule so the child has classes to join.");
            }
            else
            {
                var otherBatchIds = await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .Where(e => e.ChildId == childId && e.Status == EnrollmentStatus.Active && e.BatchId != to.Id)
                    .Select(e => e.BatchId)
                    .ToListAsync(cancellationToken);
                var others = await _unitOfWork.Repository<ClassSession>().Query()
                    .Where(s => s.BatchId != null && otherBatchIds.Contains(s.BatchId.Value)
                        && (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                        && s.ScheduledStartAtUtc > now)
                    .Select(s => new { s.ScheduledStartAtUtc, s.ScheduledEndAtUtc })
                    .ToListAsync(cancellationToken);
                var clashes = upcoming.Count(n => others.Any(o =>
                    o.ScheduledStartAtUtc < n.ScheduledEndAtUtc && o.ScheduledEndAtUtc > n.ScheduledStartAtUtc));
                if (clashes > 0)
                {
                    warnings.Add($"{clashes} upcoming class(es) of '{to.Name}' clash with the child's other batches.");
                }
            }

            var sourceHasStudents = await _unitOfWork.Repository<BatchEnrollment>().ExistsAsync(
                e => e.BatchId == from.Id && e.Status == EnrollmentStatus.Active, cancellationToken);
            if (!sourceHasStudents && await _unitOfWork.Repository<ClassSession>().ExistsAsync(
                    s => s.BatchId == from.Id && s.Status == SessionStatus.Scheduled && s.ScheduledStartAtUtc > now, cancellationToken))
            {
                warnings.Add($"'{from.Name}' has no students left but still has upcoming classes.");
            }

            return warnings;
        }

        public async Task<IReadOnlyList<BatchTransferDto>> ListTransfersAsync(Guid? childId, CancellationToken cancellationToken = default)
        {
            var query = _unitOfWork.Repository<BatchTransfer>().Query();
            if (childId.HasValue)
            {
                query = query.Where(t => t.ChildId == childId.Value);
            }

            var rows = await query.OrderByDescending(t => t.CreatedAtUtc).Take(500).ToListAsync(cancellationToken);

            var childIds = rows.Select(t => t.ChildId).Distinct().ToList();
            var children = await _unitOfWork.Repository<Child>().Query()
                .Where(c => childIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => $"{c.FirstName} {c.LastName}".Trim(), cancellationToken);
            var userIds = rows.Where(t => t.CreatedBy.HasValue).Select(t => t.CreatedBy!.Value).Distinct().ToList();
            var users = await _unitOfWork.Repository<User>().Query()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim(), cancellationToken);

            // A removed child's history goes with them.
            return rows.Where(t => children.ContainsKey(t.ChildId)).Select(t => new BatchTransferDto
            {
                Id = t.Id,
                ChildId = t.ChildId,
                ChildName = children[t.ChildId],
                FromBatchId = t.FromBatchId,
                FromBatchName = t.FromBatchName,
                ToBatchId = t.ToBatchId,
                ToBatchName = t.ToBatchName,
                Reason = t.Reason,
                TransferredBy = t.CreatedBy is { } by ? users.GetValueOrDefault(by) : null,
                TransferredAtUtc = t.CreatedAtUtc,
            }).ToList();
        }

        public async Task RemoveStudentAsync(Guid batchId, Guid childId, CancellationToken cancellationToken = default)
        {
            var enrollment = await _unitOfWork.Repository<BatchEnrollment>().FirstOrDefaultAsync(
                e => e.BatchId == batchId && e.ChildId == childId && e.Status == EnrollmentStatus.Active,
                cancellationToken)
                ?? throw new NotFoundException("No active enrollment matches this batch and child.");

            enrollment.Status = EnrollmentStatus.Withdrawn;
            _unitOfWork.Repository<BatchEnrollment>().Update(enrollment);

            await _auditLog.StageAsync(AuditAction.Update, nameof(BatchEnrollment), enrollment.Id.ToString(),
                changesJson: "{\"status\":\"Withdrawn\"}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private static string? CleanOwner(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

        private async Task<Dictionary<Guid, int>> CompletedSessionCountsAsync(List<Guid> batchIds, CancellationToken cancellationToken) =>
            await _unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.BatchId.HasValue && batchIds.Contains(s.BatchId.Value) && s.Status == SessionStatus.Completed)
                .GroupBy(s => s.BatchId!.Value)
                .Select(g => new { BatchId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.BatchId, g => g.Count, cancellationToken);

        /// <summary>Staff hear about an instalment from two classes before it is due (client, 2026-12-27: "10th, 11th or 12th session").</summary>
        public static int InstalmentAlertFrom(int dueAfterSessions) => Math.Max(1, dueAfterSessions - 2);

        public async Task<IReadOnlyList<InstalmentDueDto>> ListInstalmentsDueAsync(CancellationToken cancellationToken = default)
        {
            var batches = await _unitOfWork.Repository<Batch>().Query()
                .Where(b => b.Status != BatchStatus.Archived
                    && b.PaymentPlanType == BatchPaymentPlanType.AfterSessions && b.PaymentAfterSessionsCount != null)
                .Select(b => new { b.Id, b.Name, CourseName = b.Course.Name, b.OwnerName, Due = b.PaymentAfterSessionsCount!.Value })
                .ToListAsync(cancellationToken);
            var completed = await CompletedSessionCountsAsync(batches.Select(b => b.Id).ToList(), cancellationToken);
            var near = batches.Where(b => completed.GetValueOrDefault(b.Id) >= InstalmentAlertFrom(b.Due)).ToList();
            var nearIds = near.Select(b => b.Id).ToList();
            var students = (await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .Where(e => nearIds.Contains(e.BatchId) && e.Status == EnrollmentStatus.Active)
                    .Select(e => new
                    {
                        e.BatchId,
                        Child = e.Child.FirstName + " " + e.Child.LastName,
                        Parent = e.Child.StudentProfile.User.FirstName + " " + e.Child.StudentProfile.User.LastName,
                        e.Child.StudentProfile.User.Phone,
                    })
                    .ToListAsync(cancellationToken))
                .ToLookup(e => e.BatchId);

            return near
                .Select(b => new InstalmentDueDto
                {
                    BatchId = b.Id,
                    BatchName = b.Name,
                    CourseName = b.CourseName,
                    OwnerName = b.OwnerName,
                    CompletedSessions = completed.GetValueOrDefault(b.Id),
                    DueAfterSessions = b.Due,
                    Students = students[b.Id]
                        .OrderBy(s => s.Child)
                        .Select(s => new InstalmentDueStudentDto { ChildName = s.Child.Trim(), ParentName = s.Parent.Trim(), ParentPhone = s.Phone })
                        .ToList(),
                })
                .OrderByDescending(b => b.CompletedSessions - b.DueAfterSessions).ThenBy(b => b.BatchName)
                .ToList();
        }

        /// <summary>Everyone in the batch has paid: closes its instalment plan, so no more alerts or reminders go out.</summary>
        public async Task MarkInstalmentCollectedAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var batch = await _unitOfWork.Repository<Batch>().GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(Batch), id);
            if (batch.PaymentPlanType != BatchPaymentPlanType.AfterSessions)
            {
                return;
            }

            batch.PaymentPlanType = BatchPaymentPlanType.FullPaymentDone;
            batch.PaymentAfterSessionsCount = null;
            batch.PaymentReminderSentAtUtc = null;
            batch.PaymentAlertSessionCount = null;
            await _auditLog.StageAsync(AuditAction.Update, nameof(Batch), batch.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private IQueryable<Batch> BaseQuery()
        {
            return _unitOfWork.Repository<Batch>().Query()
                .Include(b => b.Course)
                .Include(b => b.TeacherProfile).ThenInclude(t => t.User)
                .Include(b => b.Enrollments);
        }

        private async Task<Course> ValidateAsync(SaveBatchRequest request, CancellationToken cancellationToken)
        {
            var course = await _unitOfWork.Repository<Course>().GetByIdAsync(request.CourseId, cancellationToken)
                ?? throw new NotFoundException(nameof(Course), request.CourseId);

            var teacherExists = await _unitOfWork.Repository<TeacherProfile>()
                .ExistsAsync(t => t.Id == request.TeacherProfileId, cancellationToken);
            if (!teacherExists)
            {
                throw new NotFoundException(nameof(TeacherProfile), request.TeacherProfileId);
            }

            // A negative per-class payout would make every completed class deduct from the teacher.
            if (request.TeacherPayoutPerClass < 0m)
            {
                throw new DomainValidationException("Teacher payout per class can't be negative.");
            }

            return course;
        }
    }
}
