using iucs.ace.application.Common;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.api.Services
{
    /// <summary>
    /// Drives the batch-level "Payment plan" (Full payment done / Payment after N sessions /
    /// Payment due on a specific date — see Batch.PaymentPlanType): once a day, finds every
    /// AfterSessions/DueOnDate batch whose trigger has now been reached and hasn't already sent
    /// its one-shot reminder, and emails every actively-enrolled parent. Runs on an hourly
    /// tick with the same once-per-IST-day check as BillingBackgroundService's fee reminders, so
    /// every payment-related email goes out in the same daily window.
    /// </summary>
    public class PaymentPlanReminderBackgroundService : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

        /// <summary>AppSetting holding the last IST date (yyyy-MM-dd) this ran.</summary>
        public const string LastSentKey = "billing.planRemindersLastSentOn";

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<PaymentPlanReminderBackgroundService> _logger;

        public PaymentPlanReminderBackgroundService(IServiceScopeFactory scopeFactory, ILogger<PaymentPlanReminderBackgroundService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await AlertStaffAsync(stoppingToken);
                    await RunCycleAsync(DateTime.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Payment plan reminder cycle failed; retrying next interval.");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }

        /// <summary>
        /// Client (2026-12-27): "we usually have second instalment after 12 sessions, so we should get a
        /// notification that this batch is towards 10th, 11th or 12th session". One alert per class held,
        /// from two classes before the instalment up to the class it falls on.
        /// </summary>
        public async Task AlertStaffAsync(CancellationToken cancellationToken)
        {
            using var scope = _scopeFactory.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();

            var batches = await unitOfWork.Repository<Batch>().TrackedQuery()
                .Where(b => b.Status != BatchStatus.Archived
                    && b.PaymentPlanType == BatchPaymentPlanType.AfterSessions && b.PaymentAfterSessionsCount != null
                    && (b.PaymentAlertSessionCount == null || b.PaymentAlertSessionCount < b.PaymentAfterSessionsCount))
                .ToListAsync(cancellationToken);
            if (batches.Count == 0)
            {
                return;
            }

            var ids = batches.Select(b => b.Id).ToList();
            var completed = await unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.BatchId.HasValue && ids.Contains(s.BatchId.Value) && s.Status == SessionStatus.Completed)
                .GroupBy(s => s.BatchId!.Value)
                .Select(g => new { BatchId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.BatchId, g => g.Count, cancellationToken);

            var due = batches
                .Select(b => (Batch: b, Count: completed.GetValueOrDefault(b.Id)))
                .Where(x => x.Count >= BatchService.InstalmentAlertFrom(x.Batch.PaymentAfterSessionsCount!.Value)
                    && x.Count > (x.Batch.PaymentAlertSessionCount ?? 0))
                .ToList();
            if (due.Count == 0)
            {
                return;
            }

            // Saved before sending: a crash halfway may lose one alert (the Billing page still lists
            // the batch) but never repeats it every hour.
            due.ForEach(x => x.Batch.PaymentAlertSessionCount = x.Count);
            await unitOfWork.SaveChangesAsync(cancellationToken);

            var staff = await unitOfWork.Repository<User>().Query()
                .Where(u => (u.Role == UserRole.Admin || u.Role == UserRole.AdmissionTeam) && u.Status == UserStatus.Active)
                .ToListAsync(cancellationToken);
            foreach (var (batch, count) in due)
            {
                var tokens = new Dictionary<string, string>
                {
                    ["BatchName"] = batch.Name,
                    ["Completed"] = count.ToString(),
                    ["DueAfter"] = batch.PaymentAfterSessionsCount!.Value.ToString(),
                };
                foreach (var user in staff)
                {
                    try
                    {
                        await notifications.SendTemplatedEmailAsync(
                            user.Id, user.Email, NotificationType.PaymentReminder, "instalment-due-staff", tokens, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Instalment alert failed for batch {BatchId}, user {UserId}; continuing.", batch.Id, user.Id);
                    }
                }
            }
        }

        public async Task RunCycleAsync(DateTime now, CancellationToken cancellationToken)
        {
            if (!BillingBackgroundService.IsReminderTime(now))
            {
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();

            if (!await NotificationToggles.IsEnabledAsync(unitOfWork, NotificationToggles.FeeReminders, cancellationToken))
            {
                return;
            }

            var today = IstTime.DateOf(now);

            // Archived batches are done with — nobody's tracking their collections here anymore;
            // Active and Dormant (just-finished) batches both still matter.
            var pending = await unitOfWork.Repository<Batch>().TrackedQuery()
                .Where(b => b.Status != BatchStatus.Archived
                    && b.PaymentReminderSentAtUtc == null
                    && ((b.PaymentPlanType == BatchPaymentPlanType.AfterSessions && b.PaymentAfterSessionsCount != null)
                        || (b.PaymentPlanType == BatchPaymentPlanType.DueOnDate && b.PaymentDueDate != null && b.PaymentDueDate <= today)))
                .ToListAsync(cancellationToken);

            // AfterSessions candidates need each batch's own completed-session count, which
            // DueOnDate candidates don't — one grouped query for the whole cycle instead of one
            // per batch.
            var sessionPlanBatchIds = pending
                .Where(b => b.PaymentPlanType == BatchPaymentPlanType.AfterSessions)
                .Select(b => b.Id)
                .ToList();
            var completedCountByBatch = new Dictionary<Guid, int>();
            if (sessionPlanBatchIds.Count > 0)
            {
                completedCountByBatch = await unitOfWork.Repository<ClassSession>().Query()
                    .Where(s => s.BatchId.HasValue && sessionPlanBatchIds.Contains(s.BatchId.Value) && s.Status == SessionStatus.Completed)
                    .GroupBy(s => s.BatchId!.Value)
                    .Select(g => new { BatchId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(g => g.BatchId, g => g.Count, cancellationToken);
            }

            var due = pending
                .Where(b => b.PaymentPlanType == BatchPaymentPlanType.DueOnDate
                    || completedCountByBatch.GetValueOrDefault(b.Id) >= b.PaymentAfterSessionsCount!.Value)
                .ToList();

            // Claimed even when nothing is due, so a plan falling due tonight waits for tomorrow's
            // window. Batches not reached (a crash halfway) are still unmarked and go out then too.
            if (!await BillingBackgroundService.ClaimReminderDayAsync(unitOfWork, LastSentKey, today, cancellationToken)
                || due.Count == 0)
            {
                return;
            }

            var batchIds = due.Select(b => b.Id).ToList();
            var parentUsersByBatchId = (await unitOfWork.Repository<BatchEnrollment>().Query()
                    .Where(e => batchIds.Contains(e.BatchId) && e.Status == EnrollmentStatus.Active)
                    .Select(e => new { e.BatchId, User = e.Child.StudentProfile.User })
                    .ToListAsync(cancellationToken))
                .GroupBy(e => e.BatchId)
                .ToDictionary(g => g.Key, g => g.Select(e => e.User).DistinctBy(u => u.Id).ToList());

            var remindedCount = 0;
            foreach (var batch in due)
            {
                var parents = parentUsersByBatchId.GetValueOrDefault(batch.Id, []);
                var templateKey = batch.PaymentPlanType == BatchPaymentPlanType.AfterSessions
                    ? "payment-plan-reminder-sessions"
                    : "payment-plan-reminder-date";
                var placeholders = batch.PaymentPlanType == BatchPaymentPlanType.AfterSessions
                    ? new Dictionary<string, string>
                    {
                        ["BatchName"] = batch.Name,
                        ["SessionCount"] = batch.PaymentAfterSessionsCount!.Value.ToString(),
                    }
                    : new Dictionary<string, string>
                    {
                        ["BatchName"] = batch.Name,
                        ["DueDate"] = batch.PaymentDueDate!.Value.ToString("yyyy-MM-dd"),
                    };

                foreach (var parent in parents)
                {
                    try
                    {
                        await notifications.SendTemplatedEmailAsync(
                            parent.Id, parent.Email, NotificationType.PaymentReminder, templateKey, placeholders, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Payment plan reminder failed for batch {BatchId}, parent {StudentUserId}; continuing.", batch.Id, parent.Id);
                    }
                }

                // One-shot: marked sent once every parent's been attempted, even if a recipient's
                // own send failed — otherwise a single bad address would re-alert every one of
                // this batch's other parents daily forever. A corrected plan (BatchService.UpdateAsync)
                // clears this back to null and re-arms it.
                batch.PaymentReminderSentAtUtc = DateTime.UtcNow;
                remindedCount++;
            }

            await unitOfWork.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Payment plan reminders: sent for {BatchCount} batch(es).", remindedCount);
        }
    }
}
