using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.api.Services
{
    /// <summary>
    /// Completes a class the teacher walked out of without pressing End Class. Such a class used
    /// to sit InProgress forever — never completed, never accrued, and so never flagged for
    /// payout approval even when the teacher left well before the scheduled end. Runs every 10
    /// minutes; a session qualifies once it is <see cref="Grace"/> past its scheduled end AND the
    /// teacher's own attendance shows them disconnected for at least <see cref="Grace"/> (a
    /// rejoin clears <see cref="SessionAttendance.LeftAtUtc"/>, so a teacher still teaching past
    /// the slot — the "Continue Class" flow — is never touched). The class is completed as of
    /// the moment the teacher left, which is what makes a short class land in Payout Approvals
    /// and alert Admin / Management like any other.
    /// A class held on its own meeting link (Zoom, Google Meet, ...) never tells us when the teacher
    /// left, so it is completed as of its scheduled end, <see cref="LinkGrace"/> after it.
    /// </summary>
    public class AbandonedClassCompletionBackgroundService : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);

        /// <summary>Long enough for a class that ran over and for the teacher to end it with their own notes.</summary>
        private static readonly TimeSpan LinkGrace = TimeSpan.FromHours(3);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<AbandonedClassCompletionBackgroundService> _logger;

        public AbandonedClassCompletionBackgroundService(
            IServiceScopeFactory scopeFactory,
            ILogger<AbandonedClassCompletionBackgroundService> logger)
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
                    await RunCycleAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "Abandoned-class completion cycle failed; retrying next interval.");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }

        private async Task RunCycleAsync(CancellationToken cancellationToken)
        {
            using var scope = _scopeFactory.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            var cutoff = DateTime.UtcNow.Subtract(Grace);
            var linkCutoff = DateTime.UtcNow.Subtract(LinkGrace);
            var abandoned = await unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.Status == SessionStatus.InProgress && s.ScheduledEndAtUtc < cutoff)
                .Join(unitOfWork.Repository<SessionAttendance>().Query(),
                    s => new { SessionId = s.Id, TeacherId = (Guid?)s.TeacherProfileId },
                    a => new { SessionId = a.ClassSessionId, TeacherId = a.TeacherProfileId },
                    (s, a) => new { s.Id, s.MeetingLink, s.ScheduledEndAtUtc, a.LeftAtUtc })
                .Where(x => (x.LeftAtUtc != null && x.LeftAtUtc < cutoff)
                    || (x.LeftAtUtc == null && x.MeetingLink != null && x.ScheduledEndAtUtc < linkCutoff))
                .ToListAsync(cancellationToken);

            var completed = 0;
            foreach (var item in abandoned)
            {
                // Isolated per session: a race with a teacher/admin completing it by hand must
                // not stop the rest of this cycle.
                try
                {
                    // Its own scope too, so nothing a failed class left unsaved is saved with the next one.
                    using var classScope = _scopeFactory.CreateScope();
                    var sessionService = classScope.ServiceProvider.GetRequiredService<ISessionService>();
                    await sessionService.CompleteAbandonedAsync(item.Id, item.LeftAtUtc ?? item.ScheduledEndAtUtc, cancellationToken);
                    completed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not auto-complete abandoned session {SessionId}; continuing.", item.Id);
                }
            }

            if (completed > 0)
            {
                _logger.LogInformation("Auto-completed {Count} class(es) the teacher left without ending.", completed);
            }
        }
    }
}
