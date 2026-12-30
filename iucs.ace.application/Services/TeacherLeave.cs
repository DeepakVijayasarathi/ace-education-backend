using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Services
{
    /// <summary>The leave rule of SessionService.EnsureTeacherIsFreeAsync, for booking demos.</summary>
    internal static class TeacherLeave
    {
        /// <summary>
        /// Approved leave that covers any of this time. A class-wise leave covers only the classes
        /// picked for it, not the span between them.
        /// </summary>
        public static IQueryable<LeaveRequest> During(IQueryable<LeaveRequest> leave, DateTime startUtc, DateTime endUtc) =>
            leave.Where(l => l.Status == LeaveStatus.Approved
                && (l.IsClassWise
                    ? l.Sessions.Any(s => s.ClassSession.ScheduledStartAtUtc < endUtc && s.ClassSession.ScheduledEndAtUtc > startUtc)
                    : l.StartAtUtc < endUtc && l.EndAtUtc > startUtc));
    }
}
