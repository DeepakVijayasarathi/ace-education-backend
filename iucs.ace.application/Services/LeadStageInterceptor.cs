using System.Data.Common;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// Moves an enquiry along whenever its demo booking, or that booking's class, is changed and saved,
    /// in the same save. One place, because the booking's status is written by several services.
    /// It acts only when the booking's own stage changes, so a stage set by staff stays until then.
    /// </summary>
    public sealed class LeadStageInterceptor : SaveChangesInterceptor
    {
        private readonly ILogger<LeadStageInterceptor> _logger;

        public LeadStageInterceptor(ILogger<LeadStageInterceptor> logger)
        {
            _logger = logger;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context)
            {
                try
                {
                    var changed = context.ChangeTracker.Entries()
                        .Where(e => e.State is EntityState.Modified or EntityState.Deleted
                            && e.Entity is DemoBooking or ClassSession { Type: SessionType.Demo })
                        .ToList();
                    foreach (var entry in changed)
                    {
                        if (entry.Entity is DemoBooking booking) await FollowBookingAsync(context, entry, booking, cancellationToken);
                        else await FollowClassAsync(context, entry, (ClassSession)entry.Entity, cancellationToken);
                    }
                }
                // A database error inside a transaction has already ended it, so it must reach the unit
                // of work, which retries a serialization failure. Swallowed, the save would fail for good.
                catch (Exception ex) when (ex is not OperationCanceledException
                    && !(context.Database.CurrentTransaction is not null && ex.GetBaseException() is DbException))
                {
                    _logger.LogError(ex, "An enquiry could not follow its demo booking");
                }
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private static async Task FollowBookingAsync(DbContext context, EntityEntry entry, DemoBooking booking, CancellationToken cancellationToken)
        {
            // The audit interceptor may already have turned the delete into a soft delete.
            var deleted = entry.State == EntityState.Deleted
                || (booking.IsDeleted && !Original<bool>(entry, nameof(DemoBooking.IsDeleted)));
            var oldClass = Original<Guid?>(entry, nameof(DemoBooking.ClassSessionId));
            var moved = booking.ClassSessionId is not null && booking.ClassSessionId != oldClass;
            var was = LeadDemoLink.StageFor(Original<ConversionStatus>(entry, nameof(DemoBooking.ConversionStatus)), oldClass is not null);
            var now = LeadDemoLink.StageFor(booking.ConversionStatus, booking.ClassSessionId is not null);
            if (!deleted && !moved && was == now) return;

            var leads = context.Set<Lead>();
            var lead = await leads.FirstOrDefaultAsync(l => l.DemoBookingId == booking.Id, cancellationToken);
            if (lead is null && !deleted && now == LeadStatus.Enrolled)
            {
                // Booked before enquiries were linked, or through an earlier booking for the same child.
                var id = await LeadDemoLink.FindAsync(leads.AsNoTracking(), booking, null, cancellationToken);
                lead = id is null ? null : await leads.FirstOrDefaultAsync(l => l.Id == id, cancellationToken);
                if (lead?.ChildName is not null && !LeadDemoLink.SameChild(lead.ChildName, booking.ChildName)) return;
                if (lead is not null) lead.DemoBookingId = booking.Id;
            }
            if (lead is null) return;

            if (deleted)
            {
                lead.DemoBookingId = null;
                lead.UpdatedAtUtc = DateTime.UtcNow;
                if (lead.Status is LeadStatus.DemoBooked or LeadStatus.Contacted) Move(lead, LeadStatus.Contacted, DateTime.UtcNow);
            }
            else if (lead.Status == LeadStatus.Enrolled && was != LeadStatus.Enrolled && now != LeadStatus.Enrolled)
            {
                // Enrolled some other way: only the booking that enrolled a family can undo it.
            }
            else if (moved)
            {
                // Find, not a query: the new class is usually added in this same save.
                var session = await context.Set<ClassSession>().FindAsync([booking.ClassSessionId], cancellationToken);
                Move(lead, now, session?.ScheduledStartAtUtc ?? DateTime.UtcNow);
            }
            else
            {
                Move(lead, now, DateTime.UtcNow);
            }
        }

        private static async Task FollowClassAsync(DbContext context, EntityEntry entry, ClassSession session, CancellationToken cancellationToken)
        {
            var cancelled = session.Status == SessionStatus.Cancelled
                && Original<SessionStatus>(entry, nameof(ClassSession.Status)) != SessionStatus.Cancelled;
            var newTime = session.ScheduledStartAtUtc != Original<DateTime>(entry, nameof(ClassSession.ScheduledStartAtUtc));
            if (!cancelled && !newTime) return;

            // A demo that was held, or a lead already lost, is not waiting for this class any more.
            var lead = await context.Set<Lead>().FirstOrDefaultAsync(
                l => l.Status == LeadStatus.DemoBooked && l.DemoBooking!.ClassSessionId == session.Id
                    && l.DemoBooking.ConversionStatus == ConversionStatus.DemoScheduled, cancellationToken);
            if (lead is null) return;
            if (cancelled) Move(lead, LeadStatus.Contacted, DateTime.UtcNow);
            else Move(lead, lead.Status, session.ScheduledStartAtUtc);
        }

        private static void Move(Lead lead, LeadStatus stage, DateTime followUpAtUtc)
        {
            lead.Status = stage;
            lead.FollowUpOn = stage is LeadStatus.Enrolled or LeadStatus.Lost ? null : LeadDemoLink.IndiaDay(followUpAtUtc);
            lead.UpdatedAtUtc = DateTime.UtcNow; // the audit interceptor has already run
        }

        private static T? Original<T>(EntityEntry entry, string property) => (T?)entry.Property(property).OriginalValue;
    }
}
